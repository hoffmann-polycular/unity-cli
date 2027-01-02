// MIT Copyright (c) 2025 DevBookOfArray
// See /LICENSE-MIT for the full MIT license text.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityCliConnector {
	/// <summary>
	/// Lightweight HTTP server on localhost. Receives CLI commands as POST /command,
	/// dispatches via CommandRouter, returns JSON responses.
	/// Uses ConcurrentQueue + EditorApplication.update for main-thread marshaling.
	/// Background editor throttling can still delay command execution.
	/// Survives domain reloads via InitializeOnLoad.
	/// </summary>
	[InitializeOnLoad]
	public static class HttpServer {
		const int DEFAULT_PORT = 8090;
		const int MAX_PORT_ATTEMPTS = 10;
		const int LISTENER_FAILURE_THRESHOLD = 5;
		const double AUTO_RESTART_INTERVAL = 1.0;
		const double FAILURE_LOG_INTERVAL = 5.0;
		static readonly long LISTENER_FAILURE_LOG_INTERVAL_TICKS = (long)(System.Diagnostics.Stopwatch.Frequency * FAILURE_LOG_INTERVAL);

		static volatile HttpListener s_Listener;
		static volatile CancellationTokenSource s_Cts;
		static int s_Port;
		static SynchronizationContext s_MainContext;
		static double s_NextStartAttemptTime;
		static string s_LastFailureMessage;
		static double s_LastFailureLogTime;
		static volatile bool s_Stopping;
		static volatile bool s_RestartPending;
		static long s_ListenerFaultLogTicks;
		static int s_ListenerFaultSuppressed;

		static readonly ConcurrentQueue<WorkItem> s_Queue = new();

		struct WorkItem {
			public string Command;
			public JObject Parameters;
			public TaskCompletionSource<object> Tcs;
		}

		static HttpServer() {
			s_MainContext = SynchronizationContext.Current;
			Start();
			EditorApplication.quitting += Stop;
			AssemblyReloadEvents.beforeAssemblyReload += StopListener;
			AssemblyReloadEvents.afterAssemblyReload += Start;
			EditorApplication.update += ProcessQueue;
		}

		public static int Port => Volatile.Read(ref s_Port);
		public static bool IsRunning => SafeIsListening(s_Listener);

		static void Start() {
			s_Stopping = false;
			if (IsRunning) return;
			if (s_Listener != null) StopListener();
			s_Stopping = false;

			for (var attempt = 0; attempt < MAX_PORT_ATTEMPTS; attempt++) {
				var port = DEFAULT_PORT + attempt;
				if (TryStartOnPort(port))
					return;
			}

			Heartbeat.MarkStopped();
			ScheduleRetry();
			LogStartFailure("[UnityCliConnector] Failed to start HTTP server — no available port", true);
		}

		static bool TryStartOnPort(int port) {
			HttpListener listener = null;
			CancellationTokenSource cts = null;
			try {
				listener = new HttpListener();
				listener.Prefixes.Add($"http://127.0.0.1:{port}/");
				cts = new CancellationTokenSource();
				listener.Start();
			} catch (HttpListenerException) {
				DisposeListenerAndCts(listener, cts);
				return false;
			} catch (System.Net.Sockets.SocketException) {
				// Windows/Mono throws SocketException instead of HttpListenerException
				DisposeListenerAndCts(listener, cts);
				return false;
			} catch (Exception ex) {
				DisposeListenerAndCts(listener, cts);
				ScheduleRetry();
				LogStartFailure($"[UnityCliConnector] Failed to start HTTP server on port {port}: {ex.Message}", true);
				return false;
			}

			s_Listener = listener;
			Volatile.Write(ref s_Port, port);
			s_Cts = cts;
			ClearRetry();
			ClearStartFailure();
			ResetListenerFaultThrottle();

			_ = Forget(ListenLoop(listener, cts), "ListenLoop");

			try {
				Debug.Log($"[UnityCliConnector] HTTP server started on port {port}");
			} catch {
			}
			return true;
		}

		static void DisposeListenerAndCts(HttpListener listener, CancellationTokenSource cts) {
			try {
				cts?.Cancel();
			} catch {
			}
			try {
				cts?.Dispose();
			} catch {
			}
			if (listener == null)
				return;
			try {
				listener.Close();
			} catch {
			}
		}

		static void ScheduleRetry() {
			s_NextStartAttemptTime = EditorApplication.timeSinceStartup + AUTO_RESTART_INTERVAL;
		}

		static void ClearRetry() {
			s_NextStartAttemptTime = 0;
		}

		static void LogStartFailure(string message, bool error = false) {
			var now = EditorApplication.timeSinceStartup;
			if (s_LastFailureMessage == message && now - s_LastFailureLogTime < FAILURE_LOG_INTERVAL)
				return;

			s_LastFailureMessage = message;
			s_LastFailureLogTime = now;
			if (error) Debug.LogError(message);
			else Debug.LogWarning(message);
		}

		static void ClearStartFailure() {
			s_LastFailureMessage = null;
			s_LastFailureLogTime = 0;
		}

		static void StopListener() {
			s_Stopping = true;
			s_RestartPending = false;
			ClearRetry();

			var listener = s_Listener;
			if (listener == null) return;

			var cts = s_Cts;
			s_Cts = null;
			try {
				cts?.Cancel();
			} catch {
			}
			try {
				cts?.Dispose();
			} catch {
			}

			try {
				listener.Stop();
				listener.Close();
			} catch {
			}

			s_Listener = null;
		}

		static void Stop() {
			var port = Volatile.Read(ref s_Port);
			StopListener();
			Heartbeat.MarkStopped();
			Debug.Log($"[UnityCliConnector] HTTP server stopped (was port {port})");
		}

		static void ForceEditorUpdate() {
			s_MainContext?.Post(_ => {
				try { EditorApplication.QueuePlayerLoopUpdate(); }
				catch { }
				try { UnityEditorInternal.InternalEditorUtility.RepaintAllViews(); }
				catch { }
			}, null);
		}

		static void ProcessQueue() {
			if (s_RestartPending) {
				s_RestartPending = false;
				Heartbeat.MarkStopped();
				ScheduleRetry();
			}

			if (!IsRunning && s_NextStartAttemptTime > 0 && EditorApplication.timeSinceStartup >= s_NextStartAttemptTime)
				Start();

			while (s_Queue.TryDequeue(out var item))
				_ = Forget(ProcessItem(item), "ProcessItem");
		}

		static async Task ProcessItem(WorkItem item) {
			try {
				var r = await CommandRouter.Dispatch(item.Command, item.Parameters);
				item.Tcs.TrySetResult(r);
			} catch (Exception ex) {
				var inner = ExceptionText.Unwrap(ex) ?? ex;
				SafeLogException(inner);
				item.Tcs.TrySetResult(new ErrorResponse(ExceptionText.Format(inner, item.Command, "dispatch")));
			}
		}

		static async Task Forget(Task task, string context) {
			if (task == null) return;
			try {
				await task;
			} catch (Exception ex) {
				var inner = ExceptionText.Unwrap(ex) ?? ex;
				SafeLogException(inner);
			}
		}

		static async Task ListenLoop(HttpListener listener, CancellationTokenSource cts) {
			var ct = cts.Token;
			var exitReason = "listener loop ended";
			var consecutiveFaults = 0;
			try {
				while (!ct.IsCancellationRequested) {
					if (listener == null || !SafeIsListening(listener)) {
						exitReason = "listener is no longer listening";
						break;
					}

					try {
						var context = await listener.GetContextAsync();
						consecutiveFaults = 0;
						_ = Forget(HandleRequest(context), "HandleRequest");
					} catch (ObjectDisposedException) {
						exitReason = "listener disposed";
						break;
					} catch (HttpListenerException ex) {
						if (ct.IsCancellationRequested || s_Stopping || !SafeIsListening(listener)) {
							exitReason = ct.IsCancellationRequested
								? "cancellation requested"
								: (s_Stopping ? "server stopping" : "listener is no longer listening");
							break;
						}

						consecutiveFaults++;
						LogListenerException(ex);
						if (consecutiveFaults >= LISTENER_FAILURE_THRESHOLD) {
							exitReason = $"{LISTENER_FAILURE_THRESHOLD} consecutive non-fatal listener faults";
							break;
						}
					}
				}
			} catch (Exception ex) {
				exitReason = $"unexpected listener exception: {ex.GetType().Name}";
				LogListenerException(ex);
			} finally {
				if (!ct.IsCancellationRequested && !s_Stopping && ReferenceEquals(s_Listener, listener)) {
					try {
						listener.Stop();
						listener.Close();
					} catch {
					}
					s_Listener = null;
					if (ReferenceEquals(s_Cts, cts))
						s_Cts = null;
					s_RestartPending = true;
					LogListenerExit(Volatile.Read(ref s_Port), exitReason);
				}
			}
		}

		static bool SafeIsListening(HttpListener listener) {
			if (listener == null) return false;
			try {
				return listener.IsListening;
			} catch (ObjectDisposedException) {
				return false;
			} catch (InvalidOperationException) {
				return false;
			}
		}

		static void LogListenerException(Exception ex) {
			var inner = ExceptionText.Unwrap(ex) ?? ex;
			if (!TryEnterListenerLog(out var suppressed))
				return;
			try {
				if (suppressed > 0)
					Debug.LogWarning($"[UnityCliConnector] HTTP listener fault on port {Volatile.Read(ref s_Port)}: {suppressed} earlier fault(s) suppressed.");
				Debug.LogException(inner);
			} catch {
			}
		}

		static void LogListenerExit(int port, string reason) {
			if (!TryEnterListenerLog(out var suppressed))
				return;
			try {
				var suffix = suppressed > 0 ? $" ({suppressed} earlier listener fault(s) suppressed)" : "";
				Debug.LogWarning($"[UnityCliConnector] Listener loop exited on port {port}: {reason}{suffix}");
			} catch {
			}
		}

		static bool TryEnterListenerLog(out int suppressed) {
			suppressed = 0;
			var now = System.Diagnostics.Stopwatch.GetTimestamp();
			var last = Interlocked.Read(ref s_ListenerFaultLogTicks);
			if (last == 0) {
				Interlocked.Exchange(ref s_ListenerFaultLogTicks, now);
				Interlocked.Exchange(ref s_ListenerFaultSuppressed, 0);
				return true;
			}
			if (now - last < LISTENER_FAILURE_LOG_INTERVAL_TICKS) {
				Interlocked.Increment(ref s_ListenerFaultSuppressed);
				return false;
			}
			Interlocked.Exchange(ref s_ListenerFaultLogTicks, now);
			suppressed = Interlocked.Exchange(ref s_ListenerFaultSuppressed, 0);
			return true;
		}

		static void ResetListenerFaultThrottle() {
			Interlocked.Exchange(ref s_ListenerFaultLogTicks, 0);
			Interlocked.Exchange(ref s_ListenerFaultSuppressed, 0);
		}

		static void SafeLogException(Exception ex) {
			try {
				Debug.LogException(ex);
			} catch {
			}
		}

		static async Task HandleRequest(HttpListenerContext context) {
			var request = context.Request;
			var response = context.Response;
			var responseStarted = false;
			try {
				response.ContentType = "application/json";

				// Block browser cross-origin requests — CLI uses Go HTTP client (not subject to CORS)
				if (request.HttpMethod == "OPTIONS") {
					response.StatusCode = 204;
					return;
				}

				var origin = request.Headers["Origin"];
				if (origin != null) {
					response.StatusCode = 403;
					var buf = Encoding.UTF8.GetBytes("{\"error\":\"Browser requests are not allowed\"}");
					response.ContentLength64 = buf.Length;
					responseStarted = true;
					await response.OutputStream.WriteAsync(buf, 0, buf.Length);
					return;
				}

				object result;
				var statusCode = 200;
				try {
					if (request.HttpMethod != "POST" || request.Url.AbsolutePath != "/command") {
						result = new ErrorResponse($"Expected POST /command, got {request.HttpMethod} {request.Url.AbsolutePath}");
						statusCode = 400;
					} else {
						using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
						var body = await reader.ReadToEndAsync();
						var json = JObject.Parse(body);

						var command = json["command"]?.ToString();
						var parameters = json["params"] as JObject;

						if (string.IsNullOrEmpty(command)) {
							result = new ErrorResponse("Missing 'command' field");
							statusCode = 400;
						} else {
							var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
							s_Queue.Enqueue(new WorkItem {
								Command = command,
								Parameters = parameters,
								Tcs = tcs,
							});
							ForceEditorUpdate();
							result = await tcs.Task;
						}
					}
				} catch (Exception ex) {
					var inner = ExceptionText.Unwrap(ex) ?? ex;
					SafeLogException(inner);
					result = new ErrorResponse(ExceptionText.Format(inner, null, "request"));
					statusCode = 500;
				}

				response.StatusCode = statusCode;
				var responseJson = JsonConvert.SerializeObject(result);
				var buffer = Encoding.UTF8.GetBytes(responseJson);
				response.ContentLength64 = buffer.Length;
				responseStarted = true;
				await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
			} catch (Exception ex) {
				var inner = ExceptionText.Unwrap(ex) ?? ex;
				SafeLogException(inner);
				if (!responseStarted) {
					try {
						response.StatusCode = 500;
						response.ContentType = "application/json";
						var fallback = new ErrorResponse(ExceptionText.Format(inner, null, "request"));
						var fallbackJson = JsonConvert.SerializeObject(fallback);
						var fallbackBuffer = Encoding.UTF8.GetBytes(fallbackJson);
						response.ContentLength64 = fallbackBuffer.Length;
						responseStarted = true;
						await response.OutputStream.WriteAsync(fallbackBuffer, 0, fallbackBuffer.Length);
					} catch {
					}
				}
			} finally {
				try {
					response.Close();
				} catch {
				}
			}
		}
	}
}
