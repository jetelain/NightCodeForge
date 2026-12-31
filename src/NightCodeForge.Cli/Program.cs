namespace NightCodeForge.Cli;

using System.Globalization;
using System.Text;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Handoff;
using NightCodeForge.Cli.Server;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Services;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        if (args.Length == 0)
        {
            PrintUsage();
            return 0;
        }

        var firstArg = args[0].Trim();

        if (firstArg is "--help" or "-h" or "help")
        {
            PrintUsage();
            return 0;
        }

        if (firstArg is "--version" or "-v" or "version")
        {
            Console.WriteLine($"ncf version {Constants.NcfVersion} (NightCodeForge CLI)");
            return 0;
        }

        var processRunner = new SystemProcessRunner();

        try
        {
            if (firstArg.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    PrintStatusHelp();
                    return 0;
                }

                var options = StatusCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintStatusHelp();
                    return 2;
                }

                var statusCommand = new StatusCommand();
                return await statusCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("workspace", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("workspaces", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintWorkspaceHelp();
                    return 0;
                }

                var options = WorkspaceCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintWorkspaceHelp();
                    return 2;
                }

                var workspaceCommand = new WorkspaceCommand();
                return await workspaceCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("task", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("tasks", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintTaskHelp();
                    return 0;
                }

                var options = TaskCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintTaskHelp();
                    return 2;
                }

                var taskCommand = new TaskCommand();
                return await taskCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("config", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintConfigHelp();
                    return 0;
                }

                var options = ConfigCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintConfigHelp();
                    return 2;
                }

                var configCommand = new ConfigCommand();
                return await configCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("memory", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintMemoryHelp();
                    return 0;
                }

                var options = MemoryCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintMemoryHelp();
                    return 2;
                }

                var memoryCommand = new MemoryCommand();
                return await memoryCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("triage", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintTriageHelp();
                    return 0;
                }

                var options = TriageCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintTriageHelp();
                    return 2;
                }

                var triageCommand = new TriageCommand();
                return await triageCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("ideate", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintIdeateHelp();
                    return 0;
                }

                var options = IdeateCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintIdeateHelp();
                    return 2;
                }

                var ideateCommand = new IdeateCommand();
                return await ideateCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("doctor", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    PrintDoctorHelp();
                    return 0;
                }

                var options = DoctorCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintDoctorHelp();
                    return 2;
                }

                var doctorCommand = new DoctorCommand();
                return await doctorCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("env", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintEnvHelp();
                    return 0;
                }

                var options = EnvCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintEnvHelp();
                    return 2;
                }

                var envCommand = new EnvCommand();
                return await envCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("ops", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintOpsHelp();
                    return 0;
                }

                var options = OpsCommand.ParseOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintOpsHelp();
                    return 2;
                }

                var opsCommand = new OpsCommand();
                return await opsCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("queue", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 || IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf queue list [--json]\n  ncf queue promote-urgent <taskId> [--as user|agent] [--json]\n  ncf queue reorder [--as user|agent] [--json]");
                    return 0;
                }
                var options = QueueCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new QueueCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("llm", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 || IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf llm status [--json]\n  ncf llm models [--search <text>] [--json]\n  ncf llm preload <model> [--context-tokens <N>] [--as user|agent] [--json]");
                    return 0;
                }
                var options = LlmCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new LlmCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("egress", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 || IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf egress blocked [--workspace <id|name>] [--task <id>] [--tail <N>] [--json]");
                    return 0;
                }
                var options = EgressCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new EgressCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("workflow", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("workflows", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 || IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf workflow list [--workspace <id|name>] [--json]\n  ncf workflow show <code> [--workspace <id|name>] [--json]");
                    return 0;
                }
                var options = WorkflowCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new WorkflowCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("metrics", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf metrics [--workspace <id|name>] [--days <N>] [--json]");
                    return 0;
                }
                var options = MetricsCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new MetricsCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("logs", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf logs [--source app|hangfire] [--level <lvl>] [--tail <N>] [--json]");
                    return 0;
                }
                var options = LogsCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new LogsCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("watch", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    Console.WriteLine("USAGE:\n  ncf watch [--workspace <id|name>] [--events <types>] [--json]");
                    return 0;
                }
                var options = WatchCommand.ParseOptions(remainingArgs, out var error);
                if (options == null) { Console.Error.WriteLine($"[ncf] Error: {error}"); return 2; }
                return await new WatchCommand().ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("init", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    PrintInitHelp();
                    return 0;
                }

                var options = ParseInitOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintInitHelp();
                    return 2;
                }

                var initCommand = new InitCommand(processRunner);
                return await initCommand.ExecuteAsync(options, Console.WriteLine, cts.Token);
            }

            if (firstArg.Equals("audit", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    PrintAuditHelp();
                    return 0;
                }

                var options = ParseAuditOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintAuditHelp();
                    return 2;
                }

                var auditCommand = new AuditCommand(processRunner);
                return await auditCommand.ExecuteAsync(options, Console.WriteLine, cts.Token);
            }

            if (firstArg.Equals("transcript", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("analyze", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("analyze-transcript", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequested(remainingArgs))
                {
                    PrintTranscriptHelp();
                    return 0;
                }

                var options = ParseTranscriptOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintTranscriptHelp();
                    return 2;
                }

                var transcriptCommand = new TranscriptCommand(new TranscriptAnalysisService());
                return await transcriptCommand.ExecuteAsync(options, Console.WriteLine, cts.Token);
            }

            if (firstArg.Equals("skills", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("skill", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintSkillsHelp();
                    return 0;
                }

                var options = ParseSkillsOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintSkillsHelp();
                    return 2;
                }

                var skillsCommand = new SkillsCommand();
                return await skillsCommand.ExecuteAsync(options, Console.WriteLine, cts.Token);
            }

            if (firstArg.Equals("handoff", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintHandoffHelp();
                    return 0;
                }

                var options = ParseHandoffOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintHandoffHelp();
                    return 2;
                }

                var handoffCommand = new HandoffCommand();
                return await handoffCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("server", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintServerHelp();
                    return 0;
                }

                var options = ParseServerOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintServerHelp();
                    return 2;
                }

                var serverCommand = ServerCommand.CreateDefault();
                return await serverCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("web", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("ui", StringComparison.OrdinalIgnoreCase) ||
                firstArg.Equals("open", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintWebHelp();
                    return 0;
                }

                var options = ParseWebOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintWebHelp();
                    return 2;
                }

                var webCommand = WebCommand.CreateDefault();
                return await webCommand.ExecuteAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("auth", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Length == 0 ||
                    remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintAuthHelp();
                    return 0;
                }

                var options = ParseAuthOtpOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintAuthHelp();
                    return 2;
                }

                var authCommand = AuthCommand.CreateDefault();
                return await authCommand.ExecuteOtpAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("installer", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (IsHelpRequestedBeforeSeparator(remainingArgs))
                {
                    PrintInstallerHelp();
                    return 0;
                }

                var options = ParseInstallerOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintInstallerHelp();
                    return 2;
                }

                var installerCommand = InstallerCommand.CreateDefault();
                return await installerCommand.ExecuteInstallerAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            if (firstArg.Equals("upgrade", StringComparison.OrdinalIgnoreCase))
            {
                var remainingArgs = args.Skip(1).ToArray();
                if (remainingArgs.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("-h", StringComparison.OrdinalIgnoreCase)) ||
                    (remainingArgs.Length == 1 && remainingArgs[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
                {
                    PrintUpgradeHelp();
                    return 0;
                }

                var options = ParseUpgradeOptions(remainingArgs, out var error);
                if (options == null)
                {
                    Console.Error.WriteLine($"[ncf] Error: {error}\n");
                    PrintUpgradeHelp();
                    return 2;
                }

                var installerCommand = InstallerCommand.CreateDefault();
                return await installerCommand.ExecuteUpgradeAsync(options, Console.WriteLine, Console.Error.WriteLine, cts.Token);
            }

            Console.Error.WriteLine($"[ncf] Unknown command: '{firstArg}'\n");
            PrintUsage();
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ncf] Fatal error: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    public static InitOptions? ParseInitOptions(string[] args, out string? error)
    {
        error = null;
        var options = new InitOptions();
        bool pathSet = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                options.DryRun = true;
            }
            else if (arg.Equals("--skip-format", StringComparison.OrdinalIgnoreCase))
            {
                options.SkipFormat = true;
            }
            else if (arg.Equals("--stack", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for --stack option.";
                    return null;
                }
                options.Stack = args[++i].Trim();
            }
            else if (arg.StartsWith("--stack=", StringComparison.OrdinalIgnoreCase))
            {
                options.Stack = arg.Substring("--stack=".Length).Trim();
            }
            else if (arg.StartsWith("-"))
            {
                error = $"Unrecognized option '{arg}'.";
                return null;
            }
            else
            {
                // Positional path
                if (pathSet)
                {
                    error = $"Unexpected extra argument '{arg}'.";
                    return null;
                }
                options.TargetPath = arg;
                pathSet = true;
            }
        }

        return options;
    }

    public static AuditOptions? ParseAuditOptions(string[] args, out string? error)
    {
        error = null;
        var options = new AuditOptions();
        bool pathSet = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (arg.StartsWith("-"))
            {
                error = $"Unrecognized option '{arg}'.";
                return null;
            }

            if (pathSet)
            {
                error = $"Unexpected extra argument '{arg}'.";
                return null;
            }

            options.TargetPath = arg;
            pathSet = true;
        }

        return options;
    }

    public static TranscriptOptions? ParseTranscriptOptions(string[] args, out string? error)
    {
        error = null;
        var options = new TranscriptOptions();
        bool pathSet = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (arg.Equals("--verbose", StringComparison.OrdinalIgnoreCase) || arg.Equals("-v", StringComparison.OrdinalIgnoreCase))
            {
                options.Verbose = true;
            }
            else if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                options.Json = true;
            }
            else if (arg.Equals("--limit", StringComparison.OrdinalIgnoreCase) ||
                     arg.StartsWith("--limit=", StringComparison.OrdinalIgnoreCase))
            {
                string rawLimit;
                if (arg.StartsWith("--limit=", StringComparison.OrdinalIgnoreCase))
                {
                    rawLimit = arg["--limit=".Length..];
                }
                else
                {
                    if (i + 1 >= args.Length)
                    {
                        error = "Missing value for '--limit'. Expected a non-negative integer (0 for all).";
                        return null;
                    }
                    rawLimit = args[++i];
                }

                if (!int.TryParse(rawLimit, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedLimit) ||
                    parsedLimit < 0)
                {
                    error = $"Invalid value '{rawLimit}' for '--limit'. Expected a non-negative integer (0 for all).";
                    return null;
                }

                options.Limit = parsedLimit == 0 ? null : parsedLimit;
            }
            else if (arg.StartsWith("-"))
            {
                error = $"Unrecognized option '{arg}'.";
                return null;
            }
            else
            {
                if (pathSet)
                {
                    error = $"Unexpected extra argument '{arg}'.";
                    return null;
                }
                options.TargetPath = arg;
                pathSet = true;
            }
        }

        return options;
    }

    public static SkillsOptions? ParseSkillsOptions(string[] args, out string? error)
    {
        error = null;
        var options = new SkillsOptions();

        int index = 0;
        if (args.Length > 0)
        {
            var subcommand = args[0].Trim();
            if (subcommand.Equals("install", StringComparison.OrdinalIgnoreCase))
            {
                options.Action = SkillsAction.Install;
                index = 1;
            }
            else if (subcommand.Equals("list", StringComparison.OrdinalIgnoreCase) ||
                     subcommand.Equals("ls", StringComparison.OrdinalIgnoreCase))
            {
                options.Action = SkillsAction.List;
                if (args.Length > 1)
                {
                    error = $"Unexpected argument '{args[1].Trim()}' for 'skills list'.";
                    return null;
                }
                return options;
            }
            else if (subcommand.Equals("show", StringComparison.OrdinalIgnoreCase) ||
                     subcommand.Equals("cat", StringComparison.OrdinalIgnoreCase) ||
                     subcommand.Equals("view", StringComparison.OrdinalIgnoreCase))
            {
                options.Action = SkillsAction.Show;
                for (int i = 1; i < args.Length; i++)
                {
                    var arg = args[i].Trim();
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        error = "Skill name cannot be empty.";
                        return null;
                    }
                    if (arg.StartsWith("-"))
                    {
                        error = $"Unrecognized option '{arg}'.";
                        return null;
                    }
                    if (!string.IsNullOrEmpty(options.SkillName))
                    {
                        error = $"Unexpected extra argument '{arg}'.";
                        return null;
                    }
                    options.SkillName = arg;
                }
                return options;
            }
        }

        bool pathSet = false;
        for (int i = index; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = "Argument cannot be empty.";
                return null;
            }
            if (arg.Equals("--global", StringComparison.OrdinalIgnoreCase) || arg.Equals("-g", StringComparison.OrdinalIgnoreCase))
            {
                options.Global = true;
            }
            else if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                options.DryRun = true;
            }
            else if (arg.Equals("--include-optional", StringComparison.OrdinalIgnoreCase))
            {
                options.IncludeOptional = true;
            }
            else if (arg.Equals("--skill", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].Trim().StartsWith('-'))
                {
                    error = "Missing value for '--skill' option.";
                    return null;
                }
                options.SelectedSkills.Add(args[++i].Trim());
            }
            else if (arg.StartsWith("--skill=", StringComparison.OrdinalIgnoreCase))
            {
                var val = arg["--skill=".Length..].Trim();
                if (string.IsNullOrWhiteSpace(val))
                {
                    error = "Missing value for '--skill' option.";
                    return null;
                }
                options.SelectedSkills.Add(val);
            }
            else if (arg.Equals("--dir", StringComparison.OrdinalIgnoreCase) || arg.Equals("-d", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(options.CustomDirectory))
                {
                    error = "Option '--dir' cannot be specified multiple times.";
                    return null;
                }
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].Trim().StartsWith('-'))
                {
                    error = $"Missing value for '{arg}' option.";
                    return null;
                }
                options.CustomDirectory = args[++i].Trim();
            }
            else if (arg.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("-d=", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(options.CustomDirectory))
                {
                    error = "Option '--dir' cannot be specified multiple times.";
                    return null;
                }
                var eqIndex = arg.IndexOf('=');
                var val = arg[(eqIndex + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(val))
                {
                    error = $"Missing value for '{arg[..eqIndex]}' option.";
                    return null;
                }
                options.CustomDirectory = val;
            }
            else if (arg.StartsWith("-"))
            {
                error = $"Unrecognized option '{arg}'.";
                return null;
            }
            else
            {
                if (pathSet)
                {
                    error = $"Unexpected extra argument '{arg}'.";
                    return null;
                }
                options.TargetPath = arg;
                pathSet = true;
            }
        }

        if (options.Global && !string.IsNullOrWhiteSpace(options.CustomDirectory))
        {
            error = "Cannot combine '--global' with '--dir'.";
            return null;
        }

        if (pathSet && options.Global)
        {
            error = "Cannot combine a target path with '--global'.";
            return null;
        }

        if (pathSet && !string.IsNullOrWhiteSpace(options.CustomDirectory))
        {
            error = "Cannot combine a target path with '--dir'.";
            return null;
        }

        return options;
    }

    public static HandoffOptions? ParseHandoffOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing handoff subcommand (expected: status, export, import, bindings, or reclaim).";
            return null;
        }

        var subcommandRaw = args[0].Trim();
        HandoffSubcommand subcommand;
        if (subcommandRaw.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = HandoffSubcommand.Status;
        }
        else if (subcommandRaw.Equals("export", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = HandoffSubcommand.Export;
        }
        else if (subcommandRaw.Equals("import", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = HandoffSubcommand.Import;
        }
        else if (subcommandRaw.Equals("bindings", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = HandoffSubcommand.Bindings;
        }
        else if (subcommandRaw.Equals("reclaim", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = HandoffSubcommand.Reclaim;
        }
        else
        {
            error = $"Unknown handoff subcommand '{subcommandRaw}'. Expected: status, export, import, bindings, or reclaim.";
            return null;
        }

        var options = new HandoffOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = $"Unexpected empty argument for 'handoff {subcommandRaw}'.";
                return null;
            }

            if (TryReadValueOption(args, ref i, "--install-dir", out var installDirVal, out var readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.InstallDir = installDirVal;
            }
            else if (subcommand == HandoffSubcommand.Export &&
                     TryReadValueOption(args, ref i, "--output", out var outputVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.OutputPath = outputVal;
            }
            else if (subcommand == HandoffSubcommand.Export &&
                     TryReadValueOption(args, ref i, "--send-to", out var sendToVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.SendToPeer = sendToVal;
            }
            else if (subcommand == HandoffSubcommand.Export &&
                     TryReadValueOption(args, ref i, "--dirty-policy", out var policyVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                if (!TryParseDirtyPolicy(policyVal!, out var policy))
                {
                    error = $"Invalid --dirty-policy '{policyVal}'. Expected: include, skip, or abort.";
                    return null;
                }
                options.DirtyPolicy = policy;
            }
            else if (subcommand == HandoffSubcommand.Export &&
                     arg.Equals("--backup-only", StringComparison.OrdinalIgnoreCase))
            {
                options.BackupOnly = true;
            }
            else if (subcommand == HandoffSubcommand.Import &&
                     arg.Equals("--from-taildrop", StringComparison.OrdinalIgnoreCase))
            {
                options.FromTaildrop = true;
            }
            else if (subcommand == HandoffSubcommand.Import &&
                     arg.Equals("--auto-bind", StringComparison.OrdinalIgnoreCase))
            {
                options.AutoBind = true;
            }
            else if (subcommand == HandoffSubcommand.Import &&
                     TryReadValueOption(args, ref i, "--default-repo-root", out var rootVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.DefaultRepoRoot = rootVal;
            }
            else if (subcommand == HandoffSubcommand.Import &&
                     arg.Equals("--force-overwrite-active", StringComparison.OrdinalIgnoreCase))
            {
                options.ForceOverwriteActive = true;
            }
            else if (subcommand == HandoffSubcommand.Import &&
                     arg.Equals("--resume", StringComparison.OrdinalIgnoreCase))
            {
                options.Resume = true;
            }
            else if (subcommand == HandoffSubcommand.Import &&
                     arg.Equals("--stage", StringComparison.OrdinalIgnoreCase))
            {
                options.Stage = true;
            }
            else if (subcommand == HandoffSubcommand.Reclaim &&
                     arg.Equals("--force", StringComparison.OrdinalIgnoreCase))
            {
                options.Force = true;
            }
            else if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'handoff {subcommandRaw}'.";
                return null;
            }
            else if (subcommand == HandoffSubcommand.Import && string.IsNullOrWhiteSpace(options.BundlePath))
            {
                options.BundlePath = arg;
            }
            else
            {
                error = $"Unexpected extra argument '{arg}' for 'handoff {subcommandRaw}'.";
                return null;
            }
        }

        if (subcommand == HandoffSubcommand.Import)
        {
            if (options.FromTaildrop && !string.IsNullOrWhiteSpace(options.BundlePath))
            {
                error = "Cannot combine a bundle path argument with '--from-taildrop'.";
                return null;
            }

            if (!options.FromTaildrop && string.IsNullOrWhiteSpace(options.BundlePath))
            {
                error = "Missing bundle path for 'handoff import'. Provide <bundlePath> or '--from-taildrop'.";
                return null;
            }
        }

        return options;
    }

    private static bool TryReadValueOption(
        string[] args,
        ref int index,
        string flagName,
        out string? value,
        out string? error,
        bool allowLeadingDashValue = false)
    {
        value = null;
        error = null;
        var arg = args[index].Trim();
        var prefix = flagName + "=";

        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var inline = arg[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(inline))
            {
                error = $"Missing value for '{flagName}' option.";
                return true;
            }

            value = inline;
            return true;
        }

        if (!arg.Equals(flagName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (index + 1 >= args.Length ||
            string.IsNullOrWhiteSpace(args[index + 1]) ||
            (!allowLeadingDashValue && args[index + 1].Trim().StartsWith('-')))
        {
            error = $"Missing value for '{flagName}' option.";
            return true;
        }

        value = args[++index].Trim();
        return true;
    }

    private static bool TryParseDirtyPolicy(string raw, out HandoffDirtyTreePolicy policy)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "include":
            case "includeaspatch":
                policy = HandoffDirtyTreePolicy.IncludeAsPatch;
                return true;
            case "skip":
            case "committedonly":
                policy = HandoffDirtyTreePolicy.CommittedOnly;
                return true;
            case "abort":
            case "abortondirty":
                policy = HandoffDirtyTreePolicy.AbortOnDirty;
                return true;
            default:
                policy = HandoffDirtyTreePolicy.IncludeAsPatch;
                return false;
        }
    }

    public static ServerOptions? ParseServerOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing server subcommand (expected: status, start, stop, restart, or logs).";
            return null;
        }

        var subcommandRaw = args[0].Trim();
        ServerSubcommand subcommand;
        if (subcommandRaw.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = ServerSubcommand.Status;
        }
        else if (subcommandRaw.Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = ServerSubcommand.Start;
        }
        else if (subcommandRaw.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = ServerSubcommand.Stop;
        }
        else if (subcommandRaw.Equals("restart", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = ServerSubcommand.Restart;
        }
        else if (subcommandRaw.Equals("logs", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = ServerSubcommand.Logs;
        }
        else
        {
            error = $"Unknown server subcommand '{subcommandRaw}'. Expected: status, start, stop, restart, or logs.";
            return null;
        }

        var options = new ServerOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = $"Unexpected empty argument for 'server {subcommandRaw}'.";
                return null;
            }

            if (TryReadValueOption(args, ref i, "--install-dir", out var installDirVal, out var readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.InstallDir = installDirVal;
            }
            else if (subcommand == ServerSubcommand.Status &&
                     arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                options.Json = true;
            }
            else if (subcommand is ServerSubcommand.Start or ServerSubcommand.Stop or ServerSubcommand.Restart &&
                     TryReadValueOption(args, ref i, "--timeout", out var timeoutVal, out readErr, allowLeadingDashValue: true))
            {
                if (readErr != null) { error = readErr; return null; }
                if (!int.TryParse(timeoutVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTimeout) ||
                    parsedTimeout <= 0)
                {
                    error = $"Invalid value '{timeoutVal}' for '--timeout'. Expected a positive integer (seconds).";
                    return null;
                }

                options.TimeoutSeconds = parsedTimeout;
            }
            else if (subcommand is ServerSubcommand.Start or ServerSubcommand.Restart &&
                     arg.Equals("--no-wait", StringComparison.OrdinalIgnoreCase))
            {
                options.NoWait = true;
            }
            else if (subcommand == ServerSubcommand.Start &&
                     arg.Equals("--foreground", StringComparison.OrdinalIgnoreCase))
            {
                options.Foreground = true;
            }
            else if (subcommand is ServerSubcommand.Stop or ServerSubcommand.Restart &&
                     arg.Equals("--force", StringComparison.OrdinalIgnoreCase))
            {
                options.Force = true;
            }
            else if (subcommand == ServerSubcommand.Logs &&
                     TryReadValueOption(args, ref i, "--tail", out var tailVal, out readErr, allowLeadingDashValue: true))
            {
                if (readErr != null) { error = readErr; return null; }
                if (!int.TryParse(tailVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTail) ||
                    parsedTail < 0)
                {
                    error = $"Invalid value '{tailVal}' for '--tail'. Expected a non-negative integer (0 for entire file).";
                    return null;
                }

                options.TailLines = parsedTail;
            }
            else if (subcommand == ServerSubcommand.Logs &&
                     (arg.Equals("--follow", StringComparison.OrdinalIgnoreCase) ||
                      arg.Equals("-f", StringComparison.Ordinal)))
            {
                options.Follow = true;
            }
            else if (subcommand == ServerSubcommand.Logs &&
                     arg.Equals("--launcher", StringComparison.OrdinalIgnoreCase))
            {
                options.Launcher = true;
            }
            else if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'server {subcommandRaw}'.";
                return null;
            }
            else
            {
                error = $"Unexpected extra argument '{arg}' for 'server {subcommandRaw}'.";
                return null;
            }
        }

        if (options.Foreground && options.NoWait)
        {
            error = "Cannot combine '--foreground' with '--no-wait'.";
            return null;
        }

        return options;
    }

    public static WebOptions? ParseWebOptions(string[] args, out string? error)
    {
        error = null;
        var options = new WebOptions();
        var pageSet = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = "Argument cannot be empty.";
                return null;
            }

            if (TryReadValueOption(args, ref i, "--install-dir", out var installDirVal, out var readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.InstallDir = installDirVal;
            }
            else if (TryReadValueOption(args, ref i, "--timeout", out var timeoutVal, out readErr, allowLeadingDashValue: true))
            {
                if (readErr != null) { error = readErr; return null; }
                if (!int.TryParse(timeoutVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTimeout) ||
                    parsedTimeout <= 0)
                {
                    error = $"Invalid value '{timeoutVal}' for '--timeout'. Expected a positive integer (seconds).";
                    return null;
                }

                options.TimeoutSeconds = parsedTimeout;
            }
            else if (arg.Equals("--no-start", StringComparison.OrdinalIgnoreCase))
            {
                options.NoStart = true;
            }
            else if (arg.Equals("--no-open", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("--print-url", StringComparison.OrdinalIgnoreCase))
            {
                options.NoOpen = true;
            }
            else if (arg.Equals("--root", StringComparison.OrdinalIgnoreCase))
            {
                options.Root = true;
            }
            else if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'web'.";
                return null;
            }
            else
            {
                if (pageSet)
                {
                    error = $"Unexpected extra argument '{arg}' for 'web'.";
                    return null;
                }

                options.Page = arg;
                pageSet = true;
            }
        }

        return options;
    }

    public static AuthOtpOptions? ParseAuthOtpOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0 || !args[0].Trim().Equals("otp", StringComparison.OrdinalIgnoreCase))
        {
            error = "Expected auth subcommand 'otp'. Usage: ncf auth otp [options]";
            return null;
        }

        var options = new AuthOtpOptions();
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = "Argument cannot be empty.";
                return null;
            }

            if (TryReadValueOption(args, ref i, "--install-dir", out var installDirVal, out var readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.InstallDir = installDirVal;
            }
            else if (TryReadValueOption(args, ref i, "--return-url", out var returnUrlVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.ReturnUrl = returnUrlVal!;
            }
            else if (TryReadValueOption(args, ref i, "--networks", out var networksVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.AllowedNetworks = networksVal!
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            else if (TryReadValueOption(args, ref i, "--hours", out var hoursVal, out readErr, allowLeadingDashValue: true))
            {
                if (readErr != null) { error = readErr; return null; }
                if (!int.TryParse(hoursVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedHours) ||
                    parsedHours < 1 || parsedHours > 720)
                {
                    error = $"Invalid value '{hoursVal}' for '--hours'. Expected an integer between 1 and 720.";
                    return null;
                }

                options.KeyValidForHours = parsedHours;
            }
            else if (TryReadValueOption(args, ref i, "--timeout", out var timeoutVal, out readErr, allowLeadingDashValue: true))
            {
                if (readErr != null) { error = readErr; return null; }
                if (!int.TryParse(timeoutVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTimeout) ||
                    parsedTimeout <= 0)
                {
                    error = $"Invalid value '{timeoutVal}' for '--timeout'. Expected a positive integer (seconds).";
                    return null;
                }

                options.TimeoutSeconds = parsedTimeout;
            }
            else if (arg.Equals("--no-open", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("--print-url", StringComparison.OrdinalIgnoreCase))
            {
                options.NoOpen = true;
            }
            else if (arg.Equals("--no-start", StringComparison.OrdinalIgnoreCase))
            {
                options.NoStart = true;
            }
            else
            {
                error = $"Unrecognized option '{arg}' for 'auth otp'.";
                return null;
            }
        }

        return options;
    }

    public static InstallerOptions? ParseInstallerOptions(string[] args, out string? error)
    {
        error = null;
        var options = new InstallerOptions();
        var afterSeparator = false;

        for (var i = 0; i < args.Length; i++)
        {
            var raw = args[i];
            var arg = raw.Trim();

            if (!afterSeparator && arg == "--")
            {
                afterSeparator = true;
                continue;
            }

            if (!afterSeparator &&
                TryReadValueOption(args, ref i, "--install-dir", out var installDirVal, out var readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.InstallDir = installDirVal;
                continue;
            }

            options.ForwardedArgs.Add(raw);
        }

        return options;
    }

    public static UpgradeOptions? ParseUpgradeOptions(string[] args, out string? error)
    {
        error = null;
        var options = new UpgradeOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = "Argument cannot be empty.";
                return null;
            }

            if (TryReadValueOption(args, ref i, "--install-dir", out var installDirVal, out var readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.InstallDir = installDirVal;
            }
            else if (TryReadValueOption(args, ref i, "--bundle", out var bundleVal, out readErr))
            {
                if (readErr != null) { error = readErr; return null; }
                options.BundlePath = bundleVal;
                options.AirGapped = true;
            }
            else if (arg.Equals(InstallerCommand.FlagIncludeOllamaRouter, StringComparison.OrdinalIgnoreCase))
            {
                options.IncludeOllamaRouter = true;
            }
            else if (arg.Equals(InstallerCommand.FlagPrerelease, StringComparison.OrdinalIgnoreCase))
            {
                options.Prerelease = true;
            }
            else if (arg.Equals(InstallerCommand.FlagAirGapped, StringComparison.OrdinalIgnoreCase))
            {
                options.AirGapped = true;
            }
            else if (arg.Equals(InstallerCommand.FlagQuiet, StringComparison.OrdinalIgnoreCase))
            {
                options.Quiet = true;
            }
            else
            {
                error = $"Unrecognized option '{arg}' for 'upgrade'.";
                return null;
            }
        }

        return options;
    }

    private static bool IsHelpRequested(string[] args) =>
        args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("help", StringComparison.OrdinalIgnoreCase));

    private static bool IsHelpRequestedBeforeSeparator(string[] args)
    {
        foreach (var raw in args)
        {
            var arg = raw.Trim();
            if (arg == "--")
            {
                return false;
            }

            if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                (args.Length == 1 && arg.Equals("help", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(@"NightCodeForge CLI (ncf) — Deterministic repository preparation, server control & web launcher

USAGE:
  ncf <command> [options]

COMMANDS:
  status [options]                 Show live orchestrator, queue & task snapshot via /api/v1/status
  workspace <subcommand> [options] List, show, probe, add, update, or remove workspaces via /api/v1/workspaces
  config <subcommand> [options]    Show, set, export, or declaratively apply settings via /api/v1/settings
  memory <subcommand> [options]    List, show, set, or delete workspace memory via /api/v1/workspaces/{id}/memory
  triage [options]                 Run or cancel Stage 0 untrusted triage via /api/v1/workspaces/{id}/triage
  ideate [options]                 Run headless or interactive ideation sessions via /api/v1/ideation/sessions
  task <subcommand> [options]      Inspect & mutate tasks via /api/v1/tasks
  env <subcommand> [options]       Remediate locks, containers & router affinity via /api/v1/remediation
  ops <pause|resume|concurrency>   Pause, resume, or tune GPU worker concurrency via /api/v1/operations|ops
  queue <list|promote-urgent|reorder> Inspect & manage Hangfire queues via /api/v1/queue
  llm <status|models|preload>      Inspect LLM gateway, VRAM, catalog & preload via /api/v1/llm
  egress blocked [options]         Inspect blocked outbound Envoy egress events via /api/v1/egress/blocked
  workflow <list|show> [options]   Inspect persisted workflow definitions via /api/v1/workflows
  metrics [options]                View bounded token/cost/failure metrics via /api/v1/metrics/summary
  logs [options]                   Tail redacted app or hangfire logs via /api/v1/logs
  watch [options]                  Stream live SSE control-plane events (NDJSON with --json)
  doctor [options]                 Run environment diagnostics via /api/v1/diagnostics/doctor (exit 3 if unhealthy)
  init [path] [options]            Prepare repository: gitignore, editorconfig, stack, format, skills
  audit [path]                     Audit repository readiness across the 5 pillars (0/1/2 exit codes)
  skills [install|list|show]       Install, list, or display embedded NightCodeForge agent skills
  transcript [path] [options]      Analyze execution transcript(s) for friction, metrics & advice
  handoff <subcommand> [options]   Sovereign Desktop <-> Laptop handoff (status/export/import/bindings/reclaim)
  server <subcommand> [options]    Control local NightCodeForge host (status/start/stop/restart/logs)
  web [page] [options]             Open NightCodeForge Web UI (aliases: ui, open)
  auth otp [options]               Mint a 5-minute single-use browser pairing OTP URL
  installer [options] [-- args]    Launch the NightCodeForge Installer GUI or forward CLI args
  upgrade [options]                Run an in-place upgrade via NightCodeForge Installer
  --version, -v                    Display version information
  --help, -h                       Display this help message

Run 'ncf <command> --help' for detailed options on any command.
");
    }

    private static void PrintInitHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf init [path] [options]

OPTIONS:
  [path]                           Path to the repository (default: current directory)
  --dry-run                        Preview changes without writing to disk or formatting
  --skip-format                    Skip the initial format pass
  --stack <name>                   Explicit stack override (dotnet, node, python, rust, go)
  --help, -h                       Display this help message
");
    }

    private static void PrintAuditHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf audit [path]

OPTIONS:
  [path]                           Path to the repository (default: current directory)
  --help, -h                       Display this help message

EXIT CODES:
  0                                Healthy — all 5 pillars passed verification
  1                                Warnings — advisory warnings present
  2                                Blockers — critical issues detected
");
    }

    private static void PrintSkillsHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf skills [install] [path] [options]
  ncf skills list
  ncf skills show [name]

OPTIONS:
  [path]                           Repository root for .agents/skills/ (default: current directory)
  --global, -g                     Install globally into ~/.gemini/config/skills/ and ~/.agents/skills/
  --dir, -d <path>                 Install into a custom destination directory
  --skill <name>                   Install only the specified embedded skill(s) (repeatable; supports optional skills like ncf-operator)
  --include-optional               Install optional embedded skills alongside required skills
  --dry-run                        Preview skill writes without modifying disk
  --help, -h                       Display this help message
");
    }

    private static void PrintTranscriptHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf transcript [path] [options]

ALIASES:
  analyze, analyze-transcript

OPTIONS:
  [path]                           Path to transcript markdown file or directory (default: current directory)
  --verbose, -v                    Display detailed breakdowns including top read files and turn details
  --json                           Output analysis in machine-readable JSON format
  --limit <N>                      Analyze at most the N most recent transcripts (default: 50; 0 for all)
  --help, -h                       Display this help message
");
    }

    private static void PrintHandoffHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf handoff status [--install-dir <path>]
  ncf handoff bindings [--install-dir <path>]
  ncf handoff export [--install-dir <path>] [--output <path>] [--send-to <peer>] [--dirty-policy <include|skip|abort>] [--backup-only]
  ncf handoff import [<bundlePath> | --from-taildrop] [--install-dir <path>] [--auto-bind] [--default-repo-root <path>] [--force-overwrite-active] [--resume] [--stage]
  ncf handoff reclaim [--install-dir <path>] [--force]

OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --help, -h                       Display this help message
");
    }

    private static void PrintServerHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf server status [--install-dir <path>] [--json]
  ncf server start [--install-dir <path>] [--timeout <sec>] [--no-wait] [--foreground]
  ncf server stop [--install-dir <path>] [--timeout <sec>] [--force]
  ncf server restart [--install-dir <path>] [--timeout <sec>] [--no-wait] [--force]
  ncf server logs [--install-dir <path>] [--tail <N>] [--follow|-f] [--launcher]

OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --json                           Output server status in camelCase JSON (status only)
  --timeout <sec>                  Wait timeout in seconds (start default: 30, stop default: 10)
  --no-wait                        Return immediately after launching detached process
  --foreground                     Run server attached to the current console
  --force                          Skip graceful HTTP shutdown and terminate processes directly
  --tail <N>                       Show last N lines (default: 50; 0 for entire file)
  --follow, -f                     Stream appended lines (handles truncation and daily rotation)
  --launcher                       Inspect launcher.log instead of nightcodeforge-*.log
  --help, -h                       Display this help message
");
    }

    private static void PrintWebHelp()
    {
        Console.WriteLine($@"USAGE:
  ncf web [page] [options]

ALIASES:
  ui, open

PAGES:
  {string.Join(", ", WebPageCatalog.SupportedPageNames)}

OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --no-start                       Fail instead of auto-starting when the server is unhealthy
  --no-open, --print-url           Print the resolved URL without opening a browser
  --root                           Do not auto-prefix the route with the current repo workspace ID
  --timeout <sec>                  Auto-start readiness timeout in seconds (default: 30)
  --help, -h                       Display this help message
");
    }

    private static void PrintAuthHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf auth otp [options]

OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --return-url <path>              Local destination path after pairing (default: /)
  --networks <list>                Comma-separated allowed networks: local,lan,tailscale (default: local)
  --hours <N>                      Session key lifetime in hours (1-720, default: 168)
  --no-start                       Fail instead of auto-starting when the server is unhealthy
  --no-open, --print-url           Print the 5-minute pairing URL without opening a browser
  --timeout <sec>                  Auto-start readiness timeout in seconds (default: 30)
  --help, -h                       Display this help message
");
    }

    private static void PrintInstallerHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf installer [--install-dir <path>] [-- <installerArgs...>]

DESCRIPTION:
  Launches the NightCodeForge Installer GUI detached by default.
  When CLI flags (upgrade, --upgrade, uninstall, --uninstall, --help, -h) are forwarded,
  runs attached and returns the installer exit code.

OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --help, -h                       Display this help message (use '-- --help' for installer help)
");
    }

    private static void PrintUpgradeHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf upgrade [options]

OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --include-ollamarouter           Upgrade OllamaRouter alongside NightCodeForge
  --prerelease                     Include pre-release versions
  --air-gapped                     Perform offline upgrade without network access
  --bundle <path>                  Path to offline upgrade bundle directory (implies --air-gapped)
  --quiet                          Reduce installer output verbosity
  --help, -h                       Display this help message
");
    }

    private static void PrintStatusHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf status [--json] [connection options]

CONNECTION OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --url <url>                      Explicit server base URL
  --api-key-file <path>            Read API key from file
  --api-key-stdin                  Read API key from standard input
  --allow-insecure-http            Allow plaintext HTTP to non-loopback --url
  --json                           Output deterministic camelCase JSON
  --help, -h                       Display this help message
");
    }

    private static void PrintWorkspaceHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf workspace list [--json] [connection options]
  ncf workspace show [<id|name>] [--json] [connection options]
  ncf workspace probe <path> [--json] [connection options]
  ncf workspace add <path> [--name <name>] [--branch <branch>] [--mode container|wsl|host] [--emoji <emoji>] [--color <hex>] [--build-timeout <sec>] [--test-timeout <sec>] [--init-git] [--json]
  ncf workspace update <id|name> [--name ...] [--path ...] [--branch ...] [--mode ...] [--emoji ...] [--color ...] [--build-timeout ...] [--test-timeout ...] [--container-image ...] [--json]
  ncf workspace remove <id|name> --confirm [--json]

CONNECTION OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --url <url>                      Explicit server base URL
  --api-key-file <path>            Read API key from file
  --api-key-stdin                  Read API key from standard input
  --allow-insecure-http            Allow plaintext HTTP to non-loopback --url
  --as <user|agent>                Advisory operator tag sent via X-Ncf-Actor
  --json                           Output deterministic camelCase JSON
  --help, -h                       Display this help message
");
    }

    private static void PrintConfigHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf config show [<section>] [--workspace <id|name>] [--json]
  ncf config set <section> <key=value...> [--workspace <id|name>] [--as user|agent] [--json]
  ncf config export -o <file.yaml>
  ncf config apply -f|--file <file.yaml> [--dry-run] [--as user|agent] [--json]
  ncf config profile set --role <role> [--difficulty <d>] --model <id> [--thinking <effort>] [--workspace <id|name>] [--skip-catalog-check] [--as user|agent] [--json]
  ncf config sandbox env-set (<KEY=VALUE> | <KEY> --secret (--value-env <ENV_VAR> | --stdin)) [--scope standard|ideation|both] [--workspace <id|name>] [--as user|agent] [--json]
  ncf config sandbox env-unset <KEY> [--workspace <id|name>] [--as user|agent] [--json]
  ncf config sandbox ref-add <alias> <hostPath> [--workspace <id|name>] [--as user|agent] [--json]
  ncf config sandbox ref-remove <alias> [--workspace <id|name>] [--as user|agent] [--json]

SECTIONS:
  Global:    llm, profiles, security, web-search, optimization, sandbox, egress, mdfetch-safety
  Workspace: profiles, security, sandbox

SECURITY:
  ${ENV_VAR} placeholders are resolved strictly client-side for write-only secret fields.
  Resolved secrets are refused over non-loopback plaintext http:// even with --allow-insecure-http.
");
    }

    private static void PrintMemoryHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf memory list [--workspace <id|name>] [--json]
  ncf memory show [--scope shared|local] <path|fileName> [--workspace <id|name>] [--json]
  ncf memory set <fileName> (--body ""..."" | -f|--file <path> | --stdin) [--workspace <id|name>] [--as user|agent] [--json]
  ncf memory delete <fileName> [--workspace <id|name>] --confirm [--as user|agent] [--json]
");
    }

    private static void PrintTriageHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf triage [--workspace <id|name>] (-f|--file <report.md> | --stdin) [--title ""...""] [--base-branch <branch>] [--wait] [--stream] [--cancel-on-interrupt] [--as user|agent] [--json]
  ncf triage cancel <runId> [--as user|agent] [--json]

NOTES:
  Ctrl+C during --stream detaches cleanly by default without cancelling the background triage run.
  Pass --cancel-on-interrupt to explicitly cancel the run on Ctrl+C.
");
    }

    private static void PrintIdeateHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf ideate [--workspace <id|name>] [--session <id>] [--task <id>] [--title ""...""] [--model <id>] [--prompt ""..."" | -f|--file <path> | --stdin] [--as user|agent] [--json]
  ncf ideate list [--workspace <id|name>] [--task <id>] [--json]
  ncf ideate delete <sessionId> --confirm [--as user|agent] [--json]

REPL COMMANDS (interactive TTY with no prompt flags):
  /sessions [id]                List or switch workspace ideation sessions
  /proposals                    List Draft proposals with numeric indices
  /accept <n> [--promote]       Accept proposal <n> (optionally promote to Open)
  /reject <n>                   Discard/purge Draft proposal <n>
  /answer                       Answer active pending question(s)
  /cancel                       Cancel the active turn
  /exit                         Leave REPL cleanly (session remains persisted)
");
    }

    private static void PrintTaskHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf task list [--workspace <id|name> | --all] [--status <status>] [--stage <stageId>] [--waiting] [--search <text>] [--kind <Task|Epic>] [--limit <N>] [--json]
  ncf task show <id> [--include-friction] [--json]
  ncf task friction <id> [--json]
  ncf task logs <id> [--stage <stageId>] [--level <level>] [--tail <N>] [--include-stage-output] [--json]
  ncf task diff <id> [--stat] [--json]
  ncf task conversations <id> [--stage <stageId>] [--tail <N>] [--json]   (alias: conversation)
  ncf task sync [--workspace <id|name>] [--as user|agent] [--json]
  ncf task promote [<id...>] [--all-suggested --workspace <w>] [--priority 1-5] [--merge-mode manual|auto|pr] [--difficulty <d>] [--base-branch <b>] [--dry-run] [--as user|agent] [--json]
  ncf task reject <id> [--reason ""...""] --confirm [--as user|agent] [--json]
  ncf task cancel <id> [--reason ""...""] --confirm [--as user|agent] [--json]
  ncf task demote|suspend <id> [--reason ""...""] [--confirm] [--as user|agent] [--json]
  ncf task answer <id> (--question <qid> --answer ""..."" | -f|--file <json> | --stdin) [--as user|agent] [--json]
  ncf task approve <id> [--commit-message ""...""] --confirm [--as user|agent] [--json]
  ncf task request-changes <id> --notes ""..."" [--as user|agent] [--json]
  ncf task retry-stage <id> [--hint ""...""] [--reason ""...""] [--purge-locks] [--recreate-container] [--no-release-affinity] [--as user|agent] [--json]
  ncf task restart <id> --mode preserve-work|hard-reset [--hint ""...""] [--confirm] [--as user|agent] [--json]

CONNECTION OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --url <url>                      Explicit server base URL
  --api-key-file <path>            Read API key from file
  --api-key-stdin                  Read API key from standard input
  --allow-insecure-http            Allow plaintext HTTP to non-loopback --url
  --as <user|agent>                Advisory operator tag sent via X-Ncf-Actor
  --json                           Output deterministic camelCase JSON
  --help, -h                       Display this help message
");
    }

    private static void PrintEnvHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf env purge-locks [--workspace <id|name>] [--task <id>] [--as user|agent] [--json]
  ncf env recreate-container [--workspace <id|name>] [--task <id>] [--readonly] [--as user|agent] [--json]
  ncf env reset-affinity (--session-id <id> | --task <id> --stage <stageId>) [--as user|agent] [--json]

CONNECTION OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --url <url>                      Explicit server base URL
  --api-key-file <path>            Read API key from file
  --api-key-stdin                  Read API key from standard input
  --allow-insecure-http            Allow plaintext HTTP to non-loopback --url
  --as <user|agent>                Advisory operator tag sent via X-Ncf-Actor
  --json                           Output deterministic camelCase JSON
  --help, -h                       Display this help message
");
    }

    private static void PrintOpsHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf ops pause [--reason ""...""] [--as user|agent] [--json]
  ncf ops resume [--as user|agent] [--json]
  ncf ops concurrency [--json]
  ncf ops concurrency <N> [--when-idle] [--as user|agent] [--json]
  ncf ops concurrency --cancel-pending [--as user|agent] [--json]

CONNECTION OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --url <url>                      Explicit server base URL
  --api-key-file <path>            Read API key from file
  --api-key-stdin                  Read API key from standard input
  --allow-insecure-http            Allow plaintext HTTP to non-loopback --url
  --as <user|agent>                Advisory operator tag sent via X-Ncf-Actor
  --json                           Output deterministic camelCase JSON
  --help, -h                       Display this help message
");
    }

    private static void PrintDoctorHelp()
    {
        Console.WriteLine(@"USAGE:
  ncf doctor [--workspace <id|name>] [--task <id>] [--json] [connection options]

CONNECTION OPTIONS:
  --install-dir <path>             Explicit NightCodeForge installation directory
  --url <url>                      Explicit server base URL
  --api-key-file <path>            Read API key from file
  --api-key-stdin                  Read API key from standard input
  --allow-insecure-http            Allow plaintext HTTP to non-loopback --url
  --json                           Output deterministic camelCase JSON
  --help, -h                       Display this help message

EXIT CODES:
  0                                Healthy — all diagnostic checks passed (or warnings only)
  1                                Runtime, API, authentication, or transport error
  2                                Usage, validation, or workspace ambiguity error
  3                                Unhealthy — one or more diagnostic checks failed
");
    }
}
