// MIT Copyright (c) 2025 DevBookOfArray
// See /LICENSE-MIT for the full MIT license text.



using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityCliConnector.Tools
{
    [UnityCliTool(Name = "exec", Description = "Execute arbitrary C# code at runtime. Full access to Unity and all loaded assemblies.")]
    public static class ExecuteCsharp
    {
        private static readonly string[] DefaultUsings =
        {
            "System",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Reflection",
            "System.Threading.Tasks",
            "UnityEngine",
            "UnityEngine.SceneManagement",
            "UnityEditor",
            "UnityEditor.SceneManagement",
            "UnityEditorInternal",
        };

        public class Parameters
        {
            [ToolParameter("C# code to execute. Use 'return' for output.", Required = true)]
            public string Code { get; set; }

            [ToolParameter("Additional using directives (comma-separated, e.g. Unity.Entities,Unity.Mathematics)")]
            public string[] Usings { get; set; }

            [ToolParameter("Path to csc compiler (csc.dll or csc.exe). Auto-detected if omitted.")]
            public string Csc { get; set; }

            [ToolParameter("Path to dotnet runtime. Auto-detected if omitted.")]
            public string Dotnet { get; set; }
        }

        public static async Task<object> HandleCommand(JObject parameters)
        {
            var p = new ToolParams(parameters);
            var code = p.Get("code")
                ?? (p.GetRaw("args") as JArray)?[0]?.ToString();
            if (string.IsNullOrEmpty(code))
                return new ErrorResponse("'code' required");

            var usingsToken = p.GetRaw("usings");
            var extraUsings = new List<string>();
            if (usingsToken != null)
            {
                if (usingsToken.Type == JTokenType.Array)
                    extraUsings.AddRange(usingsToken.ToObject<string[]>());
                else
                    extraUsings.AddRange(usingsToken.ToString().Split(','));
            }

            var cscPath = p.Get("csc");
            var dotnetPath = p.Get("dotnet");

            var blocking = FindBlockingConstruct(code);
            if (blocking != null)
                return ErrorResponse.Usage(
                    $"refusing to run `{blocking}`: exec runs on Unity's main thread, so a blocking call or unbounded loop wedges the Editor and the connector. " +
                    "Use a bounded loop with an iteration cap that returns a value, and wait between commands from the shell instead (skill §3 'Never wedge it yourself').");

            var source = BuildSource(code, extraUsings);
            if (source.Error != null)
                return ErrorResponse.Usage(source.Error);

            return await CompileAndExecute(source, cscPath, dotnetPath);
        }

        /// <summary>
        /// A generated compilation unit plus the mapping needed to report its
        /// compile errors against the snippet the caller actually wrote.
        /// </summary>
        private class GeneratedSource
        {
            public string Text;
            /// <summary>Generated-file line (1-based) → snippet line (1-based).</summary>
            public Dictionary<int, int> LineMap = new Dictionary<int, int>();
            /// <summary>Set when the snippet cannot be wrapped at all.</summary>
            public string Error;
        }

        /// <summary>
        /// A using directive: `using X;`, `using static X.Y;` or
        /// `using Alias = X.Y;`. Deliberately does not match `using (...)`
        /// statements or C# 8 `using var x = ...;` declarations, both of which
        /// are legal inside the method body.
        /// </summary>
        private static readonly Regex UsingDirective = new Regex(
            @"\G\s*using\s+(static\s+)?[A-Za-z_@][\w.]*\s*(=\s*[^;\n]+)?;",
            RegexOptions.Compiled);

        /// <summary>
        /// A using directive occupying a whole line on its own. Used to spot the
        /// ones HoistUsings cannot lift (they follow other code), so they can be
        /// rejected with an explanation instead of a bare syntax error.
        /// </summary>
        private static readonly Regex StrandedUsing = new Regex(
            @"^[ \t]*using\s+(static\s+)?[A-Za-z_@][\w.]*\s*(=\s*[^;\n]+)?;[ \t]*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        private static GeneratedSource BuildSource(string code, List<string> extraUsings)
        {
            var hoistedCode = HoistUsings(code.Replace("\r\n", "\n"), out var hoisted);

            var stranded = StrandedUsing.Match(hoistedCode);
            if (stranded.Success)
            {
                var strandedLine = 1;
                for (var i = 0; i < stranded.Index; i++)
                    if (hoistedCode[i] == '\n') strandedLine++;
                return new GeneratedSource
                {
                    Error = $"L{strandedLine}: '{stranded.Value.Trim()}' — using directives are only " +
                            "lifted out of an exec snippet when they come before any other code. " +
                            "Move it to the top of the snippet, or pass it via --usings.",
                };
            }

            var body = hoistedCode.Split('\n');
            var result = new GeneratedSource();
            var sb = new StringBuilder();
            var line = 0;

            foreach (var u in DefaultUsings)
            {
                sb.AppendLine($"using {u};");
                line++;
            }
            foreach (var u in extraUsings)
            {
                var trimmed = u.Trim();
                if (trimmed.Length == 0) continue;
                sb.AppendLine($"using {trimmed};");
                line++;
            }
            foreach (var h in hoisted)
            {
                sb.AppendLine(h.Key);
                result.LineMap[++line] = h.Value;
            }

            sb.AppendLine();
            sb.AppendLine("public static class __CliDynamic {");
            sb.AppendLine("  public static object Execute() {");
            line += 3;

            for (var i = 0; i < body.Length; i++)
            {
                sb.AppendLine(body[i]);
                result.LineMap[++line] = i + 1;
            }

            sb.AppendLine("  }");
            sb.AppendLine("}");

            result.Text = sb.ToString();
            return result;
        }

        /// <summary>
        /// A snippet is spliced into a method body, where `using` directives are
        /// illegal — so lift the ones the caller wrote to the front of the
        /// generated file instead of failing on them. Only directives at the
        /// very start of the snippet are lifted (`using X; return X.Y();` and
        /// the multi-line form both qualify); each is blanked out in place, so
        /// every remaining character keeps its original line.
        /// </summary>
        /// <param name="code">Snippet with newlines already normalised to \n.</param>
        /// <param name="hoisted">Directive text paired with its snippet line.</param>
        private static string HoistUsings(string code, out List<KeyValuePair<string, int>> hoisted)
        {
            hoisted = new List<KeyValuePair<string, int>>();

            var body = code.ToCharArray();
            var at = 0;
            while (at < code.Length)
            {
                var m = UsingDirective.Match(code, at);
                if (!m.Success) break;

                var line = 1;
                for (var i = 0; i < m.Index; i++)
                    if (code[i] == '\n') line++;

                hoisted.Add(new KeyValuePair<string, int>(m.Value.Trim(), line));
                for (var i = m.Index; i < m.Index + m.Length; i++)
                    if (body[i] != '\n') body[i] = ' ';

                at = m.Index + m.Length;
            }

            return new string(body);
        }

        private static async Task<object> CompileAndExecute(GeneratedSource source, string cscOverride = null, string dotnetOverride = null)
        {
            var utf8 = new UTF8Encoding(false);
            var tmpDir = Path.Combine(Path.GetTempPath(), "unity-cli-exec");
            Directory.CreateDirectory(tmpDir);

            var id = Guid.NewGuid().ToString("N").Substring(0, 8);
            var srcFile = Path.Combine(tmpDir, $"{id}.cs");
            var outFile = Path.Combine(tmpDir, $"{id}.dll");
            var rspFile = Path.Combine(tmpDir, $"{id}.rsp");

            try
            {
                File.WriteAllText(srcFile, source.Text, utf8);

                var rsp = new StringBuilder();
                rsp.AppendLine("-target:library");
                rsp.AppendLine($"-out:\"{outFile}\"");
                rsp.AppendLine("-nologo");
                rsp.AppendLine("-nowarn:0105,1701,1702");
                rsp.AppendLine("-langversion:latest");
                rsp.AppendLine($"\"{srcFile}\"");

                var added = new HashSet<string>();
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location)) continue;
                        if (!added.Add(asm.GetName().Name)) continue;
                        rsp.AppendLine($"-r:\"{asm.Location}\"");
                    }
                    catch { }
                }

                File.WriteAllText(rspFile, rsp.ToString(), utf8);

                var rspArg = $"@\"{rspFile}\"";
                var csc = FindCsc(cscOverride);
                string exe, args;

                if (csc != null && csc.EndsWith(".dll"))
                {
                    var dotnet = FindDotnet(dotnetOverride);
                    if (dotnet == null)
                        return new ErrorResponse(
                            "Cannot find dotnet runtime under: " +
                            EditorApplication.applicationContentsPath +
                            "\nSpecify the path manually with --dotnet <path>");
                    exe = dotnet;
                    args = $"exec \"{csc}\" {rspArg}";
                }
                else if (csc != null)
                {
                    exe = csc;
                    args = rspArg;
                }
                else
                {
                    return new ErrorResponse(
                        "Cannot find csc compiler under: " +
                        EditorApplication.applicationContentsPath +
                        "\nSpecify the path manually with --csc <path-to-csc.dll-or-csc.exe>");
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                using (var proc = Process.Start(psi))
                {
                    // Wait off the main thread: the compiler takes about a second,
                    // during which the Editor (and a game in play mode) keeps running.
                    // Both streams are drained concurrently, since reading one after
                    // the other deadlocks once the unread one fills its pipe buffer.
                    var stderrRead = proc.StandardError.ReadToEndAsync();
                    var stdoutRead = proc.StandardOutput.ReadToEndAsync();
                    var exited = await Task.Run(() => proc.WaitForExit(CompileTimeoutMs));
                    if (!exited)
                    {
                        try { proc.Kill(); } catch { }
                        return new ErrorResponse($"The C# compiler did not finish within {CompileTimeoutMs / 1000}s and was killed: {exe} {args}");
                    }
                    var stdout = await stdoutRead;
                    var stderr = await stderrRead;

                    if (proc.ExitCode != 0)
                    {
                        var output = string.IsNullOrEmpty(stderr) ? stdout : stderr;
                        return new ErrorResponse($"Compile error:\n{FormatErrors(output, source.LineMap)}");
                    }
                }

                var bytes = File.ReadAllBytes(outFile);
                var compiled = Assembly.Load(bytes);
                var method = compiled.GetType("__CliDynamic")?.GetMethod("Execute");
                if (method == null)
                    return new ErrorResponse("Internal error: compiled type or method not found.");

                object result;
                try
                {
                    result = method.Invoke(null, null);
                }
                catch (TargetInvocationException tie)
                {
                    var inner = tie.InnerException ?? tie;
                    return new ErrorResponse($"Runtime error: {inner.GetType().Name}: {inner.Message}");
                }
                return new SuccessResponse("OK", Serialize(result, 0));
            }
            finally
            {
                try { File.Delete(srcFile); } catch { }
                try { File.Delete(outFile); } catch { }
                try { File.Delete(rspFile); } catch { }
            }
        }

        const int CompileTimeoutMs = 30000;

        // Blocking constructs that stop EditorApplication.update and therefore the
        // heartbeat and the connector. The snippet runs on the main thread, so a
        // timeout cannot interrupt it — refuse it before compiling instead.
        static readonly Regex[] s_BlockingPatterns =
        {
            new Regex(@"\bThread\s*\.\s*Sleep\s*\(", RegexOptions.Compiled),
            new Regex(@"\bThread\s*\.\s*Join\s*\(", RegexOptions.Compiled),
            new Regex(@"\.\s*Wait\s*\(", RegexOptions.Compiled),
            new Regex(@"\.\s*WaitOne\s*\(", RegexOptions.Compiled),
            new Regex(@"\bTask\s*\.\s*Wait(All|Any)\s*\(", RegexOptions.Compiled),
            new Regex(@"\bSpinWait\b", RegexOptions.Compiled),
            new Regex(@"\.\s*GetAwaiter\s*\(\s*\)\s*\.\s*GetResult\s*\(", RegexOptions.Compiled),
            new Regex(@"\.\s*Result\b", RegexOptions.Compiled),
            new Regex(@"\bMonitor\s*\.\s*Enter\s*\(", RegexOptions.Compiled),
            new Regex(@"\bwhile\s*\(\s*true\s*\)", RegexOptions.Compiled),
            new Regex(@"\bfor\s*\(\s*;\s*;\s*\)", RegexOptions.Compiled),
            new Regex(@"\bEditorUtility\s*\.\s*DisplayDialog(Complex)?\s*\(", RegexOptions.Compiled),
            new Regex(@"\bEditorSceneManager\s*\.\s*Save(Current)?ModifiedScenesIfUserWantsTo\s*\(", RegexOptions.Compiled),
            new Regex(@"\bEditorApplication\s*\.\s*Exit\s*\(", RegexOptions.Compiled),
            new Regex(@"\bDebug\s*\.\s*Break\s*\(", RegexOptions.Compiled),
        };

        private static string FindBlockingConstruct(string code) {
            var scrubbed = StripCommentsAndStrings(code);
            foreach (var pattern in s_BlockingPatterns) {
                var match = pattern.Match(scrubbed);
                if (match.Success)
                    return match.Value.Trim();
            }
            return null;
        }

        /// <summary>
        /// Blanks comments, string literals and character literals so the blocking
        /// scan never trips on one mentioned inside a message or a comment.
        /// </summary>
        private static string StripCommentsAndStrings(string code) {
            var sb = new StringBuilder(code.Length);
            var i = 0;
            while (i < code.Length) {
                var c = code[i];
                var next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (c == '/' && next == '/') {
                    while (i < code.Length && code[i] != '\n') i++;
                    continue;
                }
                if (c == '/' && next == '*') {
                    i += 2;
                    while (i + 1 < code.Length && !(code[i] == '*' && code[i + 1] == '/')) i++;
                    i = Math.Min(code.Length, i + 2);
                    sb.Append(' ');
                    continue;
                }
                if (c == '@' && next == '"') {
                    i += 2;
                    while (i < code.Length) {
                        if (code[i] == '"') {
                            if (i + 1 < code.Length && code[i + 1] == '"') { i += 2; continue; }
                            i++;
                            break;
                        }
                        i++;
                    }
                    sb.Append(' ');
                    continue;
                }
                if (c == '"' || c == '\'') {
                    var quote = c;
                    i++;
                    while (i < code.Length) {
                        if (code[i] == '\\') { i += 2; continue; }
                        if (code[i] == quote) { i++; break; }
                        i++;
                    }
                    sb.Append(' ');
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        // Searching the Editor install takes seconds on the main thread, so
        // each exec would otherwise pay it twice. Only hits are cached.
        static string s_Csc;
        static string s_Dotnet;

        private static string FindCsc(string cscOverride = null)
        {
            if (!string.IsNullOrEmpty(cscOverride))
                return cscOverride;
            if (s_Csc != null && File.Exists(s_Csc))
                return s_Csc;

            var content = EditorApplication.applicationContentsPath;
            var cscDll = SearchFile(content, "csc.dll");
            if (cscDll != null) return s_Csc = cscDll;

            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                var cscExe = SearchFile(content, "csc.exe");
                if (cscExe != null) return s_Csc = cscExe;
            }

            return null;
        }

        /// <summary>
        /// Breadth-first, so one unreadable or vanishing directory is skipped
        /// instead of aborting the whole search (which made exec fail with
        /// "Cannot find csc compiler" now and then).
        /// </summary>
        private static string SearchFile(string root, string name)
        {
            var pending = new Queue<string>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                var dir = pending.Dequeue();
                try
                {
                    foreach (var f in Directory.GetFiles(dir, name))
                        if (Path.GetFileName(f) == name)
                            return f;
                    foreach (var sub in Directory.GetDirectories(dir))
                        pending.Enqueue(sub);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }

        private static string FindDotnet(string dotnetOverride = null)
        {
            if (!string.IsNullOrEmpty(dotnetOverride))
                return dotnetOverride;

            if (s_Dotnet != null && File.Exists(s_Dotnet))
                return s_Dotnet;

            var name = "dotnet" + (Application.platform == RuntimePlatform.WindowsEditor ? ".exe" : "");
            var found = SearchFile(EditorApplication.applicationContentsPath, name);
            if (found != null) return s_Dotnet = found;

            if (Application.platform != RuntimePlatform.WindowsEditor)
            {
                var macPaths = new[]
                {
                    "/usr/local/share/dotnet/dotnet",
                    "/opt/homebrew/bin/dotnet",
                    "/usr/local/bin/dotnet",
                };
                foreach (var p in macPaths)
                    if (File.Exists(p)) return p;
            }

            return name;
        }

        /// <summary>
        /// Rewrites csc's diagnostics to positions in the caller's snippet.
        /// Lines belonging to the generated wrapper have no snippet position,
        /// so they are reported without a misleading line number.
        /// </summary>
        private static string FormatErrors(string raw, Dictionary<int, int> lineMap)
        {
            var lines = raw.Split('\n');
            var errors = new List<string>();
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                var m = Regex.Match(trimmed, @"\((\d+),\d+\):\s*error\s+\w+:\s*(.+)");
                if (m.Success)
                {
                    var message = m.Groups[2].Value;
                    int generatedLine;
                    int snippetLine;
                    if (int.TryParse(m.Groups[1].Value, out generatedLine)
                        && lineMap != null
                        && lineMap.TryGetValue(generatedLine, out snippetLine))
                        errors.Add($"L{snippetLine}: {message}");
                    else
                        errors.Add(message);
                }
                else if (trimmed.Contains("error"))
                {
                    errors.Add(trimmed);
                }
            }
            return errors.Count > 0 ? string.Join("\n", errors) : raw;
        }

        private static object Serialize(object obj, int depth)
        {
            if (obj == null) return null;
            if (depth > 4) return obj.ToString();
            var type = obj.GetType();
            if (type.IsPrimitive || type == typeof(string) || type == typeof(decimal)) return obj;
            if (type.IsEnum) return obj.ToString();
            if (type.Name.StartsWith("FixedString")) return obj.ToString();
            if (obj is IDictionary dict)
            {
                var r = new Dictionary<string, object>();
                foreach (DictionaryEntry e in dict)
                    r[e.Key.ToString()] = Serialize(e.Value, depth + 1);
                return r;
            }
            if (obj is IEnumerable enumerable)
            {
                var list = new List<object>();
                int count = 0;
                foreach (var item in enumerable)
                {
                    if (count++ >= 100) { list.Add("... (truncated at 100)"); break; }
                    list.Add(Serialize(item, depth + 1));
                }
                return list;
            }
            if (type.IsValueType || type.IsClass)
            {
                var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
                if (fields.Length > 0)
                {
                    var r = new Dictionary<string, object>();
                    foreach (var f in fields)
                    {
                        try { r[f.Name] = Serialize(f.GetValue(obj), depth + 1); }
                        catch { r[f.Name] = "<error>"; }
                    }
                    return r;
                }
            }
            return obj.ToString();
        }
    }
}
