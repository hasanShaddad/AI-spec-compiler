using System.Globalization;
using SpecCompiler;

// Arabic is first-class: write UTF-8 whatever the console code page is, and never let the
// regional settings of the machine change a number.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
try { Console.OutputEncoding = SourceText.Utf8; }
catch (IOException) { /* no console attached; the writers below are UTF-8 anyway */ }
using var stdout = new StreamWriter(Console.OpenStandardOutput(), SourceText.Utf8);
using var stderr = new StreamWriter(Console.OpenStandardError(), SourceText.Utf8);
return CommandLine.Run(args, stdout, stderr);

namespace SpecCompiler
{
    /// <summary>Exit codes: 0 success, 1 failed build or unreadable source, 2 wrong usage.</summary>
    public static class CommandLine
    {
        private const string Usage = """
            usage: speccompiler build <project> [-o OUT] [--force]
                   speccompiler ack <project> <STORY-id> [-o OUT]

              build        compile a project to agent specifications
              ack          mark a stale story as reviewed
              -o, --out    output folder (default: <project>/out)
              --force      ignore the cache and the previous manifest
              -h, --help   show this text
            """;

        private sealed class UsageException(string message) : Exception(message);

        public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
        {
            try
            {
                if (args.Any(a => a is "-h" or "--help"))
                {
                    stdout.WriteLine(Usage);
                    return 0;
                }
                var (positional, outDir, force) = Parse(args);
                switch (positional)
                {
                    case ["build", var project]:
                        return Report(Builder.Build(project, outDir, force), stdout);
                    case ["ack", var project, var story] when !force:
                        var reviewed = Builder.Ack(project, story, outDir);
                        stdout.WriteLine(reviewed.Count > 0 ? $"{story}: reviewed against {string.Join(", ", reviewed)}" : $"{story} was not stale");
                        return 0;
                    default: throw new UsageException("expected 'build <project>' or 'ack <project> <STORY-id>'");
                }
            }
            catch (UsageException e)
            {
                stderr.WriteLine(Usage);
                stderr.WriteLine($"speccompiler: error: {e.Message}");
                return 2;
            }
            catch (Exception e) when (e is SourceException or IOException or UnauthorizedAccessException)
            {
                stderr.WriteLine($"speccompiler: error: {e.Message}");
                return 1;
            }
            catch (Exception e) when (e is DllNotFoundException || e.InnerException is DllNotFoundException)
            {
                stderr.WriteLine("speccompiler: error: the Z3 solver (libz3.dll) did not load. "
                                 + "Install the Microsoft Visual C++ Redistributable 2015-2022 (x64) and run again.");
                return 1;
            }
            catch (Exception e)
            {
                stderr.WriteLine($"speccompiler: internal error: {e}");
                return 1;
            }
        }

        private static (List<string> Positional, string? OutDir, bool Force) Parse(string[] args)
        {
            var positional = new List<string>();
            string? outDir = null;
            bool force = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a is "-o" or "--out")
                    outDir = ++i < args.Length ? args[i] : throw new UsageException($"{a} needs a folder");
                else if (a.StartsWith("--out=", StringComparison.Ordinal)) outDir = a["--out=".Length..];
                else if (a == "--force") force = true;
                else if (a.StartsWith('-')) throw new UsageException($"unknown option {a}");
                else positional.Add(a);
            }
            return (positional, outDir, force);
        }

        private static int Report(BuildResult result, TextWriter stdout)
        {
            foreach (var d in result.Diagnostics)
            {
                string line = $"{d.Str("code")} {d.Str("node_id")}: {d.Str("message")}";
                if (d.ContainsKey("source_span")) line += $"  [{d.Str("source_span")}]";
                stdout.WriteLine(line);
                if (d.ContainsKey("counter_example")) stdout.WriteLine($"    example: {Json.Inline(d["counter_example"])}");
            }
            var s = result.Stats;
            int errors = result.Diagnostics.Count(Validator.IsError), warnings = result.Diagnostics.Count - errors;
            switch (result.Status)
            {
                case BuildStatus.UpToDate:
                    stdout.WriteLine("up to date: source root hash unchanged");
                    break;
                case BuildStatus.Built:
                    stdout.WriteLine($"built: {s.Stories} stories, parsed {s.Parsed}, cache hits {s.CacheHits}, files written {s.Emitted}, unchanged {s.Unchanged}");
                    if (s.ChangedNodes.Count > 0) stdout.WriteLine("changed: " + string.Join(", ", s.ChangedNodes));
                    break;
                default:
                    stdout.WriteLine($"failed: {errors} error(s); nothing emitted");
                    break;
            }
            if (warnings > 0) stdout.WriteLine($"{warnings} warning(s)");
            return result.Status == BuildStatus.Failed ? 1 : 0;
        }
    }
}
