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
    internal static class CommandLine
    {
        private const string Usage = """
            usage: speccompiler build <project> [-o OUT] [--force]
                   speccompiler ack <project> <STORY-id> [-o OUT]
                   speccompiler story <story.yaml> --model <model.yaml> [--brd <brd.yaml>] [-o OUT]
                   speccompiler brd <brd.yaml> [--model <model.yaml>] [-o OUT]

              build        compile a project to agent specifications
              ack          mark a stale story as reviewed
              story        compile one story on its own
              brd          compile a BRD on its own
              --model      the shared model
              --brd        the BRD; with it, the story's 'covers' is checked
              -o, --out    output folder (default: "out" in the project, or beside the file)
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
                var (positional, outDir, force, model, brd) = Parse(args);
                bool single = positional is ["story" or "brd", ..];
                if (single ? force || (brd is not null && positional[0] == "brd") : model is not null || brd is not null)
                    throw new UsageException("this option does not belong to the command");
                switch (positional)
                {
                    case ["story", var file]:
                        return Report(Compiler.CompileStoryFile(file, model, brd, outDir), stdout);
                    case ["brd", var file]:
                        return Report(Compiler.CompileBrdFile(file, model, outDir), stdout);
                    case ["build", var project]:
                        return Report(Builder.Build(project, outDir, force), stdout);
                    case ["ack", var project, var story] when !force:
                        var reviewed = Builder.Ack(project, story, outDir);
                        stdout.WriteLine(reviewed.Count > 0 ? $"{story}: reviewed against {string.Join(", ", reviewed)}" : $"{story} was not stale");
                        return 0;
                    default: throw new UsageException("expected 'build <project>', 'ack <project> <STORY-id>', 'story <story.yaml>' or 'brd <brd.yaml>'");
                }
            }
            catch (UsageException e)
            {
                stderr.WriteLine(Usage);
                stderr.WriteLine($"speccompiler: error: {e.Message}");
                return 2;
            }
            catch (Exception e) when (e is SourceException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                stderr.WriteLine($"speccompiler: error: {e.Message}");
                return 1;
            }
            catch (Exception e) when (Compiler.SolverError(e))
            {
                stderr.WriteLine($"speccompiler: error: {Compiler.SolverMissing}");
                return 1;
            }
            catch (Exception e)
            {
                stderr.WriteLine($"speccompiler: internal error: {e}");
                return 1;
            }
        }

        private static (List<string> Positional, string? OutDir, bool Force, string? Model, string? Brd) Parse(string[] args)
        {
            var positional = new List<string>();
            string? outDir = null, model = null, brd = null;
            bool force = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string? Value(string name) =>
                    a == name ? ++i < args.Length ? args[i] : throw new UsageException($"{a} needs a path")
                    : a.StartsWith(name + "=", StringComparison.Ordinal) ? a[(name.Length + 1)..] : null;

                if (Value("-o") is { } o) outDir = o;
                else if (Value("--out") is { } folder) outDir = folder;
                else if (Value("--model") is { } m) model = m;
                else if (Value("--brd") is { } b) brd = b;
                else if (a == "--force") force = true;
                else if (a.StartsWith('-')) throw new UsageException($"unknown option {a}");
                else positional.Add(a);
            }
            return (positional, outDir, force, model, brd);
        }

        private static void Print(SpecDiagnostic d, TextWriter stdout)
        {
            stdout.WriteLine(d);
            if (d.CounterExample is not null) stdout.WriteLine($"    example: {d.CounterExample}");
        }

        /// <summary>One story or one BRD.</summary>
        private static int Report(SpecResult result, TextWriter stdout)
        {
            foreach (var d in result.Diagnostics) Print(d, stdout);
            int errors = result.Diagnostics.Count(d => d.IsError), warnings = result.Diagnostics.Count - errors;
            stdout.WriteLine(result.Success ? $"built: {result.OutputPath}" : $"failed: {errors} error(s); nothing emitted");
            if (warnings > 0) stdout.WriteLine($"{warnings} warning(s)");
            if (result.FeedbackPath is not null) stdout.WriteLine($"feedback: {result.FeedbackPath}");
            return result.Success ? 0 : 1;
        }

        private static int Report(BuildResult result, TextWriter stdout)
        {
            foreach (var d in result.Diagnostics) Print(SpecDiagnostic.From(d), stdout);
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
