using System;
using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Parsing;
using ParallelCopy.Core;

namespace ParallelCopy
{
    internal static class Program
    {
        // Keep in sync with <Version> in ParallelCopy.csproj.
        private const string Version = "1.1.1";
        private static readonly Option<string> SourceOpt = new Option<string>("--source", "Source file path");
        private static readonly Option<string> DestOpt = new Option<string>("--dest", "Destination file path");
        private static readonly Option<int> ThreadsOpt = new Option<int>("--threads", () => 8, "Parallel streams");
        private static readonly Option<int> BufferMbOpt = new Option<int>("--buffer-mb", () => 16, "Buffer per stream in MB");
        private static readonly Option<int> RetriesOpt = new Option<int>("--retries", () => 3, "Retry attempts per chunk");
        private static readonly Option<bool> ForceOpt = new Option<bool>("--force", () => false, "Overwrite an existing destination and start over; removes any checkpoint");
        private static readonly Option<bool> ResumeOpt = new Option<bool>("--resume", () => false, "Continue an interrupted copy from its checkpoint. Exit 9 if the checkpoint is missing or does not match, or the destination is missing or of the wrong size");
        // --noresume is the name up to 1.1.x; kept as an alias for existing scripts.
        private static readonly Option<bool> NoCheckpointOpt = new Option<bool>(new[] { "--no-checkpoint", "--noresume" }, () => false, "Write no checkpoint (a later --resume is then not possible)");
        private static readonly Option<bool> DeleteOnErrorOpt = new Option<bool>("--delete-on-error", () => false, "Delete dest on abort");
        private static readonly Option<bool> DryRunOpt = new Option<bool>("--dry-run", () => false, "Validate + show plan, don't copy");
        private static readonly Option<bool> VerifyOpt = new Option<bool>("--verify", () => false, "SHA256 verify after copy (reads both files single-threaded, may take longer than copy)");
        private static readonly Option<bool> VerifyOnlyOpt = new Option<bool>("--verify-only", () => false, "SHA256 verify without copying (reads both files single-threaded)");
        private static readonly Option<string> LogOpt = new Option<string>("--log", "Write logfile to path");
        private static readonly Option<bool> QuietOpt = new Option<bool>("--quiet", () => false, "No console output, exit code only");
        private static readonly Option<bool> VerboseOpt = new Option<bool>("--verbose", () => false, "Show detailed diagnostics");
        private static readonly Option<bool> OverlappedOpt = new Option<bool>("--overlapped", () => false, "Opt-in, experimental: overlap read and write per chunk instead of the default serial (alternating) path. Not benchmarked as faster than the default.");
        private static readonly Option<bool> NoPreallocOpt = new Option<bool>("--no-prealloc", () => false, "Write into an already pre-allocated destination of exactly the source size. For push copies to a UNC destination, where SetFileValidData is unavailable and the zero-fill fallback would cross the wire.");
        private static readonly Option<bool> PreallocOnlyOpt = new Option<bool>("--prealloc-only", () => false, "Create and pre-allocate the destination, then exit. Needs --dest and --size, takes no --source. Run this on the receiving host; the counterpart to --no-prealloc.");
        private static readonly Option<long> SizeOpt = new Option<long>("--size", () => 0L, "Destination size in bytes for --prealloc-only.");
        private static readonly Option<bool> RequireSvdOpt = new Option<bool>("--require-svd", () => false, "Fail with exit 8 instead of falling back to the zero-fill pre-allocation when SetFileValidData does not take effect. Use it wherever the instant allocation is a requirement rather than an optimisation.");

        private static readonly Option<bool> ZeroFillOpt = new Option<bool>("--zero-fill", () => false, "Pre-allocate by writing zeros instead of SetFileValidData, and do not request SeManageVolumePrivilege. The destination then never exposes old disk content; costs one extra write of the full size. Not with --require-svd, --no-prealloc or --resume.");

        private static int Main(string[] args)
        {
            // Handle --version before System.CommandLine (avoids conflict with built-in --version)
            if (args.Length == 1 && args[0] == "--version")
            {
                Console.WriteLine("ParallelCopy v" + Version);
                Console.WriteLine("Copyright (c) 2026 Thomas Kronawitter. MIT License.");
                Console.WriteLine("Built with assistance from Claude (Anthropic).");
                return 0;
            }

            // SeManageVolumePrivilege is no longer enabled here at startup:
            // FileAllocator asks for it only on the SetFileValidData path, so
            // runs that never call it (--zero-fill, --no-prealloc, --resume,
            // --verify-only, --dry-run) leave the token unchanged.

            var rootCmd = new RootCommand("ParallelCopy v" + Version + " - parallel byte-range file copy")
            {
                SourceOpt, DestOpt, ThreadsOpt, BufferMbOpt, RetriesOpt,
                ForceOpt, ResumeOpt, NoCheckpointOpt, DeleteOnErrorOpt, DryRunOpt,
                VerifyOpt, VerifyOnlyOpt, LogOpt, QuietOpt, VerboseOpt,
                OverlappedOpt, NoPreallocOpt, PreallocOnlyOpt, SizeOpt, RequireSvdOpt, ZeroFillOpt
            };

            rootCmd.SetHandler(ctx =>
            {
                var r = ctx.ParseResult;
                bool quiet = r.GetValueForOption(QuietOpt);

                // --prealloc-only runs where the source is unreachable by design,
                // so it requires --dest and --size instead of --source.
                bool preallocOnly = r.GetValueForOption(PreallocOnlyOpt);
                if (preallocOnly)
                {
                    if (string.IsNullOrEmpty(r.GetValueForOption(DestOpt)))
                    {
                        if (!quiet) Console.WriteLine("ERROR: --dest is required for --prealloc-only.");
                        ctx.ExitCode = 3;
                        return;
                    }
                }
                else if (string.IsNullOrEmpty(r.GetValueForOption(SourceOpt)) || string.IsNullOrEmpty(r.GetValueForOption(DestOpt)))
                {
                    if (!quiet) Console.WriteLine("ERROR: --source and --dest are required.");
                    ctx.ExitCode = 3;
                    return;
                }

                var options = new CopyOptions
                {
                    Source = r.GetValueForOption(SourceOpt),
                    Dest = r.GetValueForOption(DestOpt),
                    Threads = r.GetValueForOption(ThreadsOpt),
                    BufferMb = r.GetValueForOption(BufferMbOpt),
                    Retries = r.GetValueForOption(RetriesOpt),
                    Force = r.GetValueForOption(ForceOpt),
                    Resume = r.GetValueForOption(ResumeOpt),
                    NoCheckpoint = r.GetValueForOption(NoCheckpointOpt),
                    DeleteOnError = r.GetValueForOption(DeleteOnErrorOpt),
                    DryRun = r.GetValueForOption(DryRunOpt),
                    Verify = r.GetValueForOption(VerifyOpt),
                    VerifyOnly = r.GetValueForOption(VerifyOnlyOpt),
                    LogPath = r.GetValueForOption(LogOpt),
                    Quiet = r.GetValueForOption(QuietOpt),
                    Verbose = r.GetValueForOption(VerboseOpt),
                    Overlapped = r.GetValueForOption(OverlappedOpt),
                    NoPrealloc = r.GetValueForOption(NoPreallocOpt),
                    PreallocOnly = preallocOnly,
                    Size = r.GetValueForOption(SizeOpt),
                    RequireSvd = r.GetValueForOption(RequireSvdOpt),
                    ZeroFill = r.GetValueForOption(ZeroFillOpt)
                };

                ctx.ExitCode = FileCopyOrchestrator.Execute(options);
            });

            // UseDefaults() minus three parts, with parse errors on exit 3:
            // - UseParseErrorReporting(3): an unknown option or a bad value
            //   ("--threads abc") is a parameter error like every other one,
            //   not exit 1 (copy error).
            // - No CancelOnProcessTermination: Ctrl+C belongs to UserCancel.
            // - No directives and no RegisterWithDotnetSuggest, which writes a
            //   registration file for the dotnet-suggest global tool.
            var parser = new CommandLineBuilder(rootCmd)
                .UseVersionOption()
                .UseHelp()
                .UseTypoCorrections()
                .UseParseErrorReporting(3)
                .UseExceptionHandler(errorExitCode: 1)
                .Build();

            return parser.Invoke(args);
        }
    }
}
