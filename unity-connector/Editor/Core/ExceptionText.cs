// MIT Copyright (c) 2025 DevBookOfArray
// See /LICENSE-MIT for the full MIT license text.

using System;
using System.Collections.Generic;
using System.Text;

namespace UnityCliConnector {
	public static class ExceptionText {
		const int MAX_LENGTH = 2000;
		const string UNKNOWN_ERROR = "Unknown error";
		const string CONSOLE_HINT = " (full stack in Unity Console)";
		static readonly char[] LINE_BREAKS = { '\r', '\n' };

		sealed class Entry {
			public string TypeName;
			public string Message;
		}

		public static string Format(Exception ex, string command = null, string phase = null) {
			string prefix = null;
			try {
				var normalizedPhase = NormalizePhase(phase, command);
				prefix = BuildPrefix(command, normalizedPhase);
				if (ex == null)
					return prefix + UNKNOWN_ERROR;
				return FormatException(ex, prefix);
			} catch {
				try {
					if (prefix == null) {
						var normalizedPhase = NormalizePhase(phase, command);
						prefix = BuildPrefix(command, normalizedPhase);
					}
					return prefix + UNKNOWN_ERROR;
				} catch {
					return "Request error: " + UNKNOWN_ERROR;
				}
			}
		}

		public static Exception Unwrap(Exception ex) {
			try {
				while (ex != null) {
					if (ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null) {
						ex = tie.InnerException;
						continue;
					}
					if (ex is AggregateException aggregate) {
						if (aggregate.InnerExceptions == null || aggregate.InnerExceptions.Count == 0)
							return aggregate;
						ex = aggregate.InnerExceptions[0];
						continue;
					}
					return ex;
				}
				return null;
			} catch {
				return ex;
			}
		}

		static string NormalizePhase(string phase, string command) {
			if (phase == "handler" || phase == "dispatch" || phase == "request")
				return phase;
			return string.IsNullOrEmpty(command) ? "request" : "dispatch";
		}

		static string BuildPrefix(string command, string phase) {
			if (!string.IsNullOrEmpty(command))
				return command + " failed (" + phase + "): ";
			if (phase == "request")
				return "Request error: ";
			return "Request failed: ";
		}

		static string FormatException(Exception ex, string prefix) {
			var root = Unwrap(ex) ?? ex;
			var entries = new List<Entry>();
			entries.Add(new Entry {
				TypeName = SafeTypeName(root),
				Message = FirstLine(SafeMessage(root)),
			});
			var current = root;
			for (var i = 0; i < 3; i++) {
				current = current?.InnerException;
				if (current == null)
					break;
				current = Unwrap(current) ?? current;
				entries.Add(new Entry {
					TypeName = SafeTypeName(current),
					Message = FirstLine(SafeMessage(current)),
				});
			}

			var full = Compose(prefix, entries, false);
			if (full.Length <= MAX_LENGTH)
				return full;

			var overhead = prefix.Length + CONSOLE_HINT.Length + 3;
			for (var i = 0; i < entries.Count; i++) {
				overhead += entries[i].TypeName.Length + 2;
				if (i > 0)
					overhead += 3;
			}
			var messageBudget = MAX_LENGTH - overhead;
			if (messageBudget < 0)
				return HardTruncate(full);

			var remaining = messageBudget;
			for (var i = 0; i < entries.Count; i++) {
				var message = entries[i].Message ?? "";
				if (message.Length <= remaining) {
					remaining -= message.Length;
				} else {
					var keep = remaining > 0 ? remaining : 0;
					entries[i].Message = message.Substring(0, keep);
					remaining = 0;
				}
			}

			var truncated = Compose(prefix, entries, true);
			return truncated.Length <= MAX_LENGTH ? truncated : HardTruncate(truncated);
		}

		static string Compose(string prefix, List<Entry> entries, bool appendEllipsis) {
			var sb = new StringBuilder();
			sb.Append(prefix);
			for (var i = 0; i < entries.Count; i++) {
				if (i > 0)
					sb.Append(" -> ");
				sb.Append(entries[i].TypeName).Append(": ").Append(entries[i].Message);
			}
			sb.Append(CONSOLE_HINT);
			if (appendEllipsis)
				sb.Append("...");
			return sb.ToString();
		}

		static string HardTruncate(string value) {
			if (string.IsNullOrEmpty(value))
				return UNKNOWN_ERROR;
			if (value.Length <= MAX_LENGTH)
				return value;
			var cut = MAX_LENGTH - 3;
			if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
				cut--;
			return value.Substring(0, cut) + "...";
		}

		static string SafeTypeName(Exception ex) {
			try {
				if (ex == null)
					return "Exception";
				var type = ex.GetType();
				return type.FullName ?? type.Name;
			} catch {
				return "Exception";
			}
		}

		static string SafeMessage(Exception ex) {
			try {
				return ex?.Message ?? "";
			} catch {
				return "";
			}
		}

		static string FirstLine(string message) {
			if (string.IsNullOrEmpty(message))
				return "";
			var index = message.IndexOfAny(LINE_BREAKS);
			return index >= 0 ? message.Substring(0, index) : message;
		}
	}
}
