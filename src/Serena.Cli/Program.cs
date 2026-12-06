// Serena.Cli - Command-line interface entry point
// Project setup, MCP server management, and configuration

using System.CommandLine;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Serena.Core.Config;
using Serena.Core.Project;
using Serena.Lsp;
using Serena.Lsp.LanguageServers;

namespace Serena.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var rootCommand = new RootCommand { Description = "Serena - .NET MCP coding agent" };
        rootCommand.Add(CreateServeCommand());
        rootCommand.Add(CreateConfigCommand());
        rootCommand.Add(CreateRegisterCommand());
        rootCommand.Add(CreateListProjectsCommand());
        rootCommand.Add(CreateSetupCommand());
        rootCommand.Add(CreateDoctorCommand());
        rootCommand.Add(CreateVersionCommand());
        rootCommand.Add(CreateProjectCommand());
        rootCommand.Add(SymbolsCommand.Create());

        var parseResult = rootCommand.Parse(args);
        return await parseResult.InvokeAsync();
    }

    private static Command CreateServeCommand()
    {
        var projectOption = new Option<string?>("--project") { Description = "Project name or path to activate" };
        var transportOption = new Option<string?>("--transport")
        {
            Description = "Transport: stdio (default) or streamable-http",
            DefaultValueFactory = _ => "stdio"
        };
        var portOption = new Option<int>("--port")
        {
            Description = "Port for the streamable-http transport (default 9122)",
            DefaultValueFactory = _ => 9122
        };
        var command = new Command("serve") { Description = "Start the MCP server (stdio by default, or streamable HTTP)" };
        command.Add(projectOption);
        command.Add(transportOption);
        command.Add(portOption);

        command.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            string? project = parseResult.GetValue(projectOption);
            string transport = parseResult.GetValue(transportOption) ?? "stdio";
            int port = parseResult.GetValue(portOption);

            var mcpArgs = new List<string>();
            if (project is not null)
            {
                mcpArgs.Add("--project");
                mcpArgs.Add(project);
            }
            mcpArgs.Add("--transport");
            mcpArgs.Add(transport);
            mcpArgs.Add("--port");
            mcpArgs.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Serena.Mcp.Program.Main([.. mcpArgs]);
        });

        return command;
    }

    private static Command CreateConfigCommand()
    {
        var command = new Command("config") { Description = "Show or edit configuration" };

        var showCommand = new Command("show") { Description = "Show current configuration" };
        showCommand.SetAction((ParseResult _) =>
        {
            string configPath = Path.Combine(SerenaPaths.Instance.SerenaUserHomeDir, "config.yml");
            Console.WriteLine(File.Exists(configPath)
                ? File.ReadAllText(configPath)
                : "No configuration file found. Run 'serena config init' to create one.");
        });

        var initCommand = new Command("init") { Description = "Initialize default configuration" };
        initCommand.SetAction((ParseResult _) =>
        {
            string configPath = Path.Combine(SerenaPaths.Instance.SerenaUserHomeDir, "config.yml");
            if (File.Exists(configPath))
            {
                Console.WriteLine($"Configuration already exists at: {configPath}");
            }
            else
            {
                SerenaPaths.Instance.EnsureDirectories();
                File.WriteAllText(configPath, """
                    # Serena Configuration
                    # Add your projects below:
                    projects: []
                    # default_project: my-project
                    """.Replace("                    ", ""));
                Console.WriteLine($"Created configuration at: {configPath}");
            }
        });

        command.Add(showCommand);
        command.Add(initCommand);
        return command;
    }

    private static Command CreateRegisterCommand()
    {
        var pathArg = new Argument<string>("path") { Description = "Path to the project directory" };
        var nameOption = new Option<string?>("--name") { Description = "Project name (defaults to directory name)" };
        var descOption = new Option<string?>("--description") { Description = "Project description" };

        var command = new Command("register") { Description = "Register a project in ~/.serena/config.yml" };
        command.Add(pathArg);
        command.Add(nameOption);
        command.Add(descOption);

        command.SetAction((ParseResult parseResult) =>
        {
            string rawPath = parseResult.GetValue(pathArg)!;
            string projectPath = Path.GetFullPath(rawPath);
            string? name = parseResult.GetValue(nameOption);
            string? description = parseResult.GetValue(descOption);

            if (!Directory.Exists(projectPath))
            {
                Console.Error.WriteLine($"Error: Directory not found: {projectPath}");
                return;
            }

            name ??= Path.GetFileName(projectPath);

            string configPath = Path.Combine(SerenaPaths.Instance.SerenaUserHomeDir, "config.yml");
            var configLogger = NullLogger<SerenaConfig>.Instance;

            var result = SerenaConfig.LoadFromFile(configPath, configLogger);
            var config = result.IsSuccess ? result.Value : new SerenaConfig(configLogger);

            config.RegisterProject(new RegisteredProject
            {
                Name = name,
                Path = projectPath,
                Description = description
            });

            // Save back to YAML
            var model = new
            {
                projects = config.RegisteredProjects.Values.Select(p => new
                {
                    name = p.Name,
                    path = p.Path,
                    description = p.Description
                }).ToArray(),
                default_project = config.DefaultProject
            };

            SerenaPaths.Instance.EnsureDirectories();
            YamlConfigLoader.Save(configPath, model);
            Console.WriteLine($"Registered project '{name}' at {projectPath}");
        });

        return command;
    }

    private static Command CreateListProjectsCommand()
    {
        var command = new Command("list-projects") { Description = "Show registered projects" };

        command.SetAction((ParseResult _) =>
        {
            string configPath = Path.Combine(SerenaPaths.Instance.SerenaUserHomeDir, "config.yml");
            var configLogger = NullLogger<SerenaConfig>.Instance;

            var result = SerenaConfig.LoadFromFile(configPath, configLogger);
            if (!result.IsSuccess)
            {
                Console.Error.WriteLine($"Error loading config: {result.Error}");
                return;
            }

            var config = result.Value;
            if (config.RegisteredProjects.Count == 0)
            {
                Console.WriteLine("No projects registered. Use 'serena register <path>' to add one.");
                return;
            }

            Console.WriteLine("Registered Projects:");
            Console.WriteLine();
            foreach (var project in config.RegisteredProjects.Values)
            {
                string marker = project.Name == config.DefaultProject ? " (default)" : "";
                Console.WriteLine($"  {project.Name}{marker}");
                Console.WriteLine($"    Path: {project.Path}");
                if (project.Description is not null)
                {
                    Console.WriteLine($"    Description: {project.Description}");
                }
                Console.WriteLine();
            }
        });

        return command;
    }

    private static Command CreateSetupCommand()
    {
        var command = new Command("setup") { Description = "Initialize .serena/ directory in the current project" };

        command.SetAction((ParseResult _) =>
        {
            string projectRoot = Directory.GetCurrentDirectory();
            string serenaDir = Path.Combine(projectRoot, ".serena");

            if (Directory.Exists(serenaDir))
            {
                Console.WriteLine($".serena directory already exists at: {serenaDir}");
                return;
            }

            Directory.CreateDirectory(serenaDir);
            string projectYml = Path.Combine(serenaDir, "project.yml");
            string projectName = Path.GetFileName(projectRoot);

            File.WriteAllText(projectYml, $"""
                # Serena Project Configuration
                project_name: {projectName}
                languages:
                - csharp
                encoding: utf-8
                """);

            Directory.CreateDirectory(Path.Combine(serenaDir, "memories"));

            Console.WriteLine($"Initialized .serena directory at: {serenaDir}");
            Console.WriteLine($"  Created: project.yml");
            Console.WriteLine($"  Created: memories/");
            Console.WriteLine();
            Console.WriteLine($"Next: Run 'serena register {projectRoot}' to register this project.");
        });

        return command;
    }

    private static Command CreateDoctorCommand()
    {
        var command = new Command("doctor") { Description = "Check language server prerequisites and availability" };

        command.SetAction((ParseResult _) => RunDoctor());

        return command;
    }

    private static void RunDoctor()
    {
        Console.WriteLine("Serena Doctor — checking language server prerequisites");
        Console.WriteLine();

        CheckPrerequisite("node", "--version", "Node.js", "https://nodejs.org");
        CheckPrerequisite("npm", "--version", "npm", "Bundled with Node.js");
        CheckPrerequisite("dotnet", "--version", ".NET SDK", "https://dot.net");
        Console.WriteLine();

        string lsBase = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".serena-dotnet", "language-servers");

        string dotnetToolsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dotnet", "tools");

        Console.WriteLine("Language Servers:");

        // C# — installed as a dotnet global tool
        CheckLanguageServer("C# (Roslyn)", "roslyn-language-server",
            localDir: null, dotnetToolsDir: dotnetToolsDir,
            installHint: "auto-installs on first C# request; or: dotnet tool install -g roslyn-language-server --prerelease");

        // TypeScript — installed locally via npm
        CheckLanguageServer("TypeScript", "typescript-language-server",
            localDir: Path.Combine(lsBase, "typescript"), dotnetToolsDir: null,
            installHint: "auto-installs locally on first TypeScript/JavaScript request (requires Node.js/npm)");

        // Python — installed locally via npm
        CheckLanguageServer("Python (Pyright)", "pyright-langserver",
            localDir: Path.Combine(lsBase, "python"), dotnetToolsDir: null,
            installHint: "auto-installs locally on first Python request (requires Node.js/npm)");

        // Rust — user-installed
        CheckLanguageServer("Rust (rust-analyzer)", "rust-analyzer",
            localDir: null, dotnetToolsDir: null,
            installHint: "rustup component add rust-analyzer");

        // Go — user-installed
        CheckLanguageServer("Go (gopls)", "gopls",
            localDir: null, dotnetToolsDir: null,
            installHint: "go install golang.org/x/tools/gopls@latest");

        CheckLanguageServer("Java (JDT LS)", "jdtls",
            localDir: null, dotnetToolsDir: null,
            installHint: "install Eclipse JDT LS and put jdtls in PATH, or configure server_path");
        CheckLanguageServer("Kotlin", "kotlin-language-server",
            localDir: null, dotnetToolsDir: null,
            installHint: "install kotlin-language-server and put it in PATH, or configure server_path");
        CheckLanguageServer("C / C++ (clangd)", "clangd",
            localDir: null, dotnetToolsDir: null,
            installHint: "install LLVM/clangd and put clangd in PATH");
        CheckLanguageServer("Ruby (Solargraph)", "solargraph",
            localDir: null, dotnetToolsDir: null,
            installHint: "gem install solargraph");
        CheckLanguageServer("PHP (Phpactor)", "phpactor",
            localDir: null, dotnetToolsDir: null,
            installHint: "install Phpactor and put phpactor in PATH, or configure server_path");
        CheckLanguageServer("Bash", "bash-language-server",
            localDir: null, dotnetToolsDir: null,
            installHint: "npm install -g bash-language-server");
        CheckLanguageServer("Dart", "dart",
            localDir: null, dotnetToolsDir: null,
            installHint: "install the Dart SDK and put dart in PATH");
        CheckLanguageServer("Elixir", "elixir-ls",
            localDir: null, dotnetToolsDir: null,
            installHint: "install ElixirLS and put elixir-ls in PATH, or configure server_path");

        Console.WriteLine();
        Console.WriteLine("Roslyn, TypeScript, and Pyright are auto-installed when first needed.");
        Console.WriteLine("All other servers must be in PATH or configured with server_path; see README Language Support.");
    }

    private static void CheckLanguageServer(string displayName, string binaryName,
        string? localDir, string? dotnetToolsDir, string? installHint = null)
    {
        // Check local npm install
        if (localDir is not null)
        {
            string binDir = Path.Combine(localDir, "node_modules", ".bin");
            string[] extensions = PlatformUtils.IsWindows ? [".cmd", ".exe", ""] : [""];
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(binDir, binaryName + ext);
                if (File.Exists(candidate))
                {
                    Console.WriteLine($"  ✓ {displayName,-25} {candidate} (local)");
                    return;
                }
            }
        }

        // Check dotnet tools dir
        if (dotnetToolsDir is not null)
        {
            string[] extensions = PlatformUtils.IsWindows ? [".exe", ".cmd", ""] : [""];
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dotnetToolsDir, binaryName + ext);
                if (File.Exists(candidate))
                {
                    Console.WriteLine($"  ✓ {displayName,-25} {candidate} (dotnet tool)");
                    return;
                }
            }
        }

        // Check global PATH
        string? globalPath = FindExecutable(binaryName);
        if (globalPath is not null)
        {
            Console.WriteLine($"  ✓ {displayName,-25} {globalPath} (global)");
            return;
        }

        Console.WriteLine($"  ✗ {displayName,-25} not found" +
            (installHint is null ? string.Empty : $" — {installHint}"));
    }

    private static bool CheckPrerequisite(string binary, string versionArg, string displayName, string installHint)
    {
        try
        {
            string fileName = PlatformUtils.IsWindows && binary == "npm" ? "npm.cmd" : binary;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = versionArg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                Console.WriteLine($"  ✗ {displayName,-25} not found — {installHint}");
                return false;
            }
            string version = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(TimeSpan.FromSeconds(10));
            Console.WriteLine($"  ✓ {displayName,-25} {version}");
            return true;
        }
        catch
        {
            Console.WriteLine($"  ✗ {displayName,-25} not found — {installHint}");
            return false;
        }
    }

    private static string? FindExecutable(string name)
    {
        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        string[] extensions = PlatformUtils.IsWindows ? [".exe", ".cmd", ".bat", ""] : [""];

        foreach (string dir in pathVar.Split(Path.PathSeparator))
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    private static Command CreateVersionCommand()
    {
        var command = new Command("version") { Description = "Show version info" };

        command.SetAction((ParseResult _) =>
        {
            var assembly = Assembly.GetExecutingAssembly();
            var version = assembly.GetName().Version ?? new Version(0, 1, 0);
            Console.WriteLine($"Serena .NET v{version.Major}.{version.Minor}.{version.Build}");
            Console.WriteLine($"Runtime: {Environment.Version}");
            Console.WriteLine($"OS: {Environment.OSVersion}");
        });

        return command;
    }

    private static Command CreateProjectCommand()
    {
        var projectCommand = new Command("project") { Description = "Project management commands" };
        projectCommand.Add(CreateProjectIndexCommand());
        projectCommand.Add(CreateProjectIndexFileCommand());
        projectCommand.Add(CreateProjectInventoryCommand());
        projectCommand.Add(CreateProjectOverviewCommand());
        projectCommand.Add(CreateProjectParserCheckCommand());
        return projectCommand;
    }

    /// <summary>
    /// Compares the parser's outline of every indexed C# file with the outline stored in the
    /// index (built by whichever path produced it), so a server-built index can be checked
    /// against the parser before trusting the parser alone.
    /// </summary>
    private static Command CreateProjectParserCheckCommand()
    {
        var pathArg = new Argument<string>("path")
        {
            Description = "Path to the project directory (default: current directory)",
            Arity = ArgumentArity.ZeroOrOne
        };
        var maxOption = new Option<int>("--max")
        {
            Description = "Files with differences to list",
            DefaultValueFactory = _ => 20
        };

        var command = new Command("parser-check")
        {
            Description = "Compare the parser's C# outlines with the outlines stored in the index and report the differences"
        };
        command.Add(pathArg);
        command.Add(maxOption);

        command.SetAction(parseResult =>
        {
            string projectRoot = Path.GetFullPath(parseResult.GetValue(pathArg) ?? ".");
            int max = parseResult.GetValue(maxOption);
            var manager = new LanguageServerManager(projectRoot, new LanguageServerRegistry(), NullLoggerFactory.Instance);
            var cache = manager.GetOrLoadSymbolCache(Language.CSharp);
            if (cache is null)
            {
                Console.Error.WriteLine("No C# index under .serena/cache/csharp.");
                return 1;
            }

            // The server returns a flat SymbolInformation list for files inside a loaded project and a
            // hierarchy for the rest, so two views are compared: the leaves (name and kind, what the
            // symbol-name index and find_symbol match on) and, where the index is hierarchical, the paths.
            int files = 0, sameLeaves = 0, samePaths = 0, hierarchical = 0, missingOnDisk = 0;
            var differences = new List<(string Path, int OnlyStored, int OnlyParser, string Sample)>();
            foreach (string key in cache.Keys)
            {
                if (!File.Exists(key))
                {
                    missingOnDisk++;
                    continue;
                }
                var stored = cache.TryGetUnchecked(key);
                if (stored is null)
                {
                    continue;
                }
                files++;
                var parsed = Serena.Lsp.Outline.CSharpSyntaxOutline.Build(key, File.ReadAllText(key));
                var storedLeaves = Leaves(stored).ToHashSet(StringComparer.Ordinal);
                var parserLeaves = Leaves(parsed).ToHashSet(StringComparer.Ordinal);
                bool isHierarchical = stored.Any(s => s.Kind == Serena.Lsp.Protocol.Types.SymbolKind.Namespace || s.Children.Count > 0);
                if (isHierarchical)
                {
                    hierarchical++;
                    if (NamePaths(stored).ToHashSet(StringComparer.Ordinal).SetEquals(NamePaths(parsed)))
                    {
                        samePaths++;
                    }
                }
                if (storedLeaves.SetEquals(parserLeaves))
                {
                    sameLeaves++;
                    continue;
                }
                var onlyStored = storedLeaves.Except(parserLeaves).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var onlyParser = parserLeaves.Except(storedLeaves).OrderBy(x => x, StringComparer.Ordinal).ToList();
                string sample = string.Join(" | ", onlyStored.Take(2).Select(s => "index " + s).Concat(onlyParser.Take(2).Select(s => "parser " + s)));
                differences.Add((Path.GetRelativePath(projectRoot, key), onlyStored.Count, onlyParser.Count, sample));
            }

            Console.WriteLine($"{files} indexed C# file(s) compared by leaf name and kind: {sameLeaves} identical, {differences.Count} differ" +
                              (missingOnDisk > 0 ? $", {missingOnDisk} no longer on disk" : ""));
            Console.WriteLine($"{hierarchical} stored as a hierarchy (the rest are the server's flat list): {samePaths} with identical name paths");
            foreach (var (path, onlyStored, onlyParser, sample) in differences
                         .OrderByDescending(d => d.OnlyStored + d.OnlyParser).Take(max))
            {
                Console.WriteLine($"  {path}: {onlyStored} only in index, {onlyParser} only in parser; {sample}");
            }
            return 0;

            // Paths are built by walking the tree: a deserialized symbol has no Parent link, so NamePath would be the leaf alone.
            static IEnumerable<string> NamePaths(IEnumerable<Serena.Lsp.Client.UnifiedSymbolInformation> symbols, string prefix = "")
            {
                foreach (var symbol in symbols)
                {
                    string name = symbol.OverloadIndex is { } index ? $"{symbol.Name}[{index}]" : symbol.Name;
                    string path = prefix.Length == 0 ? name : $"{prefix}/{name}";
                    yield return $"{path} [{(int)symbol.Kind}]";
                    foreach (string child in NamePaths(symbol.Children, path))
                    {
                        yield return child;
                    }
                }
            }

            static IEnumerable<string> Leaves(IEnumerable<Serena.Lsp.Client.UnifiedSymbolInformation> symbols)
            {
                foreach (var symbol in symbols)
                {
                    if (symbol.Kind != Serena.Lsp.Protocol.Types.SymbolKind.Namespace)
                    {
                        yield return $"{symbol.Name} [{(int)symbol.Kind}]";
                    }
                    foreach (string child in Leaves(symbol.Children))
                    {
                        yield return child;
                    }
                }
            }
        });

        return command;
    }

    private static Command CreateProjectOverviewCommand()
    {
        var pathArg = new Argument<string>("path")
        {
            Description = "Path to the project directory (default: current directory)",
            Arity = ArgumentArity.ZeroOrOne
        };

        var command = new Command("overview")
        {
            Description = "Rewrite the generated project overview memory (generated/project-overview) from the existing " +
                          "index and inventory, without a language server. `project index` writes it as well."
        };
        command.Add(pathArg);

        command.SetAction(parseResult =>
        {
            string projectRoot = Path.GetFullPath(parseResult.GetValue(pathArg) ?? ".");
            if (!Directory.Exists(projectRoot))
            {
                Console.Error.WriteLine($"Error: Directory not found: {projectRoot}");
                return 1;
            }

            var loggerFactory = NullLoggerFactory.Instance;
            var project = new SerenaProject(projectRoot, NullLogger<SerenaProject>.Instance);
            var manager = new LanguageServerManager(projectRoot, new LanguageServerRegistry(), loggerFactory);
            var caches = new Dictionary<Language, Serena.Lsp.Caching.SymbolCache<Serena.Lsp.Client.UnifiedSymbolInformation[]>>();
            string cacheRoot = Path.Combine(projectRoot, ".serena", "cache");
            if (Directory.Exists(cacheRoot))
            {
                foreach (string dir in Directory.EnumerateDirectories(cacheRoot))
                {
                    if (Enum.TryParse<Language>(Path.GetFileName(dir), ignoreCase: true, out var language)
                        && manager.GetOrLoadSymbolCache(language) is { } cache)
                    {
                        caches[language] = cache;
                    }
                }
            }

            string written = ProjectOverviewBuilder.Write(project, caches, loggerFactory);
            Console.WriteLine($"Overview written to {written}");
            Console.WriteLine($"Agents read it with read_memory \"{ProjectOverviewBuilder.MemoryName}\"; it is shown by activate_project.");
            return 0;
        });

        return command;
    }

    private static Command CreateProjectInventoryCommand()
    {
        var pathArg = new Argument<string>("path")
        {
            Description = "Path to the project directory (default: current directory)",
            Arity = ArgumentArity.ZeroOrOne
        };

        var command = new Command("inventory")
        {
            Description = "Rebuild only the inventory of package and project references and configuration keys " +
                          "(seconds, no language server). `project index` builds it as well."
        };
        command.Add(pathArg);

        command.SetAction(parseResult =>
        {
            string projectRoot = Path.GetFullPath(parseResult.GetValue(pathArg) ?? ".");
            if (!Directory.Exists(projectRoot))
            {
                Console.Error.WriteLine($"Error: Directory not found: {projectRoot}");
                return 1;
            }

            var project = new SerenaProject(projectRoot, NullLogger<SerenaProject>.Instance);
            int rows = ProjectIndexer.BuildInventory(
                projectRoot, project, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
            Console.WriteLine(
                $"Inventory: {rows} row(s) written to " +
                Path.Combine(projectRoot, ".serena", "cache", Serena.Lsp.Caching.ProjectInventory.FileName));
            return 0;
        });

        return command;
    }

    private static Command CreateProjectIndexCommand()
    {
        var pathArg = new Argument<string>("path")
        {
            Description = "Path to the project directory (default: current directory)",
            Arity = ArgumentArity.ZeroOrOne
        };

        var logLevelOption = new Option<string>("--log-level")
        {
            Description = "Log level for indexing (Debug, Information, Warning, Error, Critical)",
            DefaultValueFactory = _ => "Warning"
        };

        var timeoutOption = new Option<double>("--timeout")
        {
            Description = "Timeout in seconds for indexing a single file",
            DefaultValueFactory = _ => 10.0
        };

        var solutionOption = new Option<string?>("--solution")
        {
            Description = "Limit indexing to the C# projects in this .sln/.slnx while keeping the cache at the repository root"
        };

        var parallelismOption = new Option<int>("--parallelism")
        {
            Description = "Files to request from the language server at once " +
                $"(default: half the logical CPUs, at most 8; {ProjectIndexer.DefaultParallelism} on this machine)",
            DefaultValueFactory = _ => ProjectIndexer.DefaultParallelism
        };

        var restartEveryOption = new Option<int?>("--restart-every")
        {
            Description = "Restart each language server after this many files; 0 never restarts. " +
                $"Default: every {ProjectIndexer.AutoRestartInterval} files, only while the server has no " +
                "workspace loaded (large repositories without a solution scope), where Roslyn otherwise " +
                "slows down with every file"
        };

        var serverOption = new Option<bool>("--server")
        {
            Description = "Outline C# through the Roslyn language server instead of the parser (the pre-0.7 behaviour: " +
                          "loads the workspace, minutes instead of seconds). Other languages always use their server."
        };

        var command = new Command("index")
        {
            Description = "Index a project: outline every source file (C# by the parser, no language server), capture " +
                          "identifier occurrences, build the inventory and write the project overview memory"
        };
        command.Add(pathArg);
        command.Add(logLevelOption);
        command.Add(timeoutOption);
        command.Add(solutionOption);
        command.Add(parallelismOption);
        command.Add(restartEveryOption);
        command.Add(serverOption);

        command.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            string rawPath = parseResult.GetValue(pathArg) ?? ".";
            string projectRoot = Path.GetFullPath(rawPath);
            string logLevel = parseResult.GetValue(logLevelOption) ?? "Warning";
            double timeout = parseResult.GetValue(timeoutOption);
            string? rawSolution = parseResult.GetValue(solutionOption);
            int parallelism = parseResult.GetValue(parallelismOption);
            int? restartEvery = parseResult.GetValue(restartEveryOption);
            bool useServer = parseResult.GetValue(serverOption);

            if (!Directory.Exists(projectRoot))
            {
                Console.Error.WriteLine($"Error: Directory not found: {projectRoot}");
                return 1;
            }

            if (parallelism < 1)
            {
                Console.Error.WriteLine("Error: --parallelism must be 1 or more");
                return 1;
            }

            if (restartEvery < 0)
            {
                Console.Error.WriteLine("Error: --restart-every must be 0 or more");
                return 1;
            }

            IReadOnlyList<string>? solutionPaths = null;
            if (!string.IsNullOrWhiteSpace(rawSolution))
            {
                string solutionPath = Path.GetFullPath(
                    Path.IsPathRooted(rawSolution)
                        ? rawSolution
                        : Path.Combine(projectRoot, rawSolution));
                if (!File.Exists(solutionPath))
                {
                    Console.Error.WriteLine($"Error: Solution not found: {solutionPath}");
                    return 1;
                }
                solutionPaths = [solutionPath];

                var scopedProject = new SerenaProject(
                    projectRoot, NullLogger<SerenaProject>.Instance);
                scopedProject.UpdateAndPersistCSharpScope(solutionPaths);
            }

            var loggerFactory = LoggerFactory.Create(builder =>
            {
                builder.AddConsole();
                builder.SetMinimumLevel(Enum.Parse<LogLevel>(logLevel, ignoreCase: true));
            });

            var registry = new LanguageServerRegistry();
            BuiltInLanguageServers.RegisterAll(registry, loggerFactory);
            AdditionalLanguageServers.RegisterAll(registry, loggerFactory);
            var indexer = new ProjectIndexer(registry, loggerFactory);

            Console.WriteLine($"Indexing symbols in {projectRoot} …");
            if (solutionPaths is not null)
            {
                Console.WriteLine($"Solution scope: {solutionPaths[0]}");
                Console.WriteLine("Saved as the active C# scope in .serena/project.yml");
            }

            var result = await indexer.IndexProjectAsync(
                projectRoot,
                onProgress: ReportIndexProgress,
                onStatus: status => { Console.WriteLine($"  {status}"); Console.Out.Flush(); },
                perFileTimeout: TimeSpan.FromSeconds(timeout),
                solutionPaths: solutionPaths,
                maxParallelism: parallelism,
                restartEvery: restartEvery,
                useLanguageServer: useServer,
                ct: ct);

            Console.WriteLine();
            Console.WriteLine();

            await ReportIndexResultAsync(result, projectRoot, ct);
            return 0;
        });

        return command;
    }

    // v1.0.33: when stdout is redirected/piped, '\r' is a literal character, not
    // a cursor reset — every progress write concatenates onto the previous one
    // (produces an unreadable smear). Detect once and downshift to periodic
    // WriteLine in that case. Also truncate paths so interactive output doesn't
    // leak prior content when a longer path is followed by a shorter one.
    private static readonly bool s_progressInteractive = !Console.IsOutputRedirected;
    private const int ProgressMaxPathChars = 80;
    private static int s_lastReportedPercent = -1;

    private static void ReportIndexProgress(IndexProgress progress)
    {
        string status = progress.Success ? "✓" : "✗";
        int pct = progress.TotalFiles > 0
            ? (int)(100.0 * progress.CurrentFile / progress.TotalFiles)
            : 0;
        string path = TruncatePath(progress.FilePath, ProgressMaxPathChars);

        if (s_progressInteractive)
        {
            // Pad to a fixed width so a shorter path doesn't leave trailing
            // characters from the previous (longer) one visible after \r.
            string line = $"  [{pct,3}%] {progress.CurrentFile}/{progress.TotalFiles} {status} {path}";
            Console.Write($"\r{line.PadRight(110)}");
        }
        else
        {
            // Redirected stdout is commonly captured into an agent context.
            // Five-percent checkpoints keep it useful without spending ~100
            // lines on an unchanged large-solution cache verification.
            bool crossedCheckpoint = s_lastReportedPercent < 0
                || pct == 100
                || pct / 5 != s_lastReportedPercent / 5;
            if (crossedCheckpoint || !progress.Success)
            {
                s_lastReportedPercent = pct;
                Console.WriteLine($"  [{pct,3}%] {progress.CurrentFile}/{progress.TotalFiles} {status} {path}");
            }
        }

        if (!progress.Success)
        {
            if (s_progressInteractive)
            {
                Console.WriteLine();
            }
            Console.Error.WriteLine($"    Error: {progress.Error}");
        }
    }

    private static string TruncatePath(string path, int maxChars)
    {
        if (path.Length <= maxChars)
        {
            return path;
        }
        // Keep the tail (filename + parent directories) — most informative.
        return "…" + path[^(maxChars - 1)..];
    }

    private static async Task ReportIndexResultAsync(
        IndexResult result, string projectRoot, CancellationToken ct)
    {
        Console.WriteLine("Indexed files per language:");
        foreach (var (lang, count) in result.FilesPerLanguage)
        {
            Console.WriteLine($"  {lang.ToIdentifier()}: {count}");
        }

        if (result.SkippedFiles > 0)
        {
            Console.WriteLine($"  (skipped {result.SkippedFiles} files with no matching language server)");
        }

        if (result.Failures.Count > 0)
        {
            string logDir = Path.Combine(projectRoot, ".serena", "logs");
            Directory.CreateDirectory(logDir);
            string logFile = Path.Combine(logDir, "indexing.txt");

            var lines = result.Failures.SelectMany(f => new[] { f.FilePath, f.Error, "" });
            await File.WriteAllLinesAsync(logFile, lines, ct);

            Console.WriteLine();
            Console.WriteLine($"Failed to index {result.Failures.Count} files, see:");
            Console.WriteLine($"  {logFile}");
        }
    }

    private static Command CreateProjectIndexFileCommand()
    {
        var fileArg = new Argument<string>("file") { Description = "Path to the source file to index" };
        var projectOption = new Option<string?>("--project") { Description = "Project root directory (default: current directory)" };
        var verboseOption = new Option<bool>("--verbose", "-v") { Description = "Print detailed symbol information" };

        var command = new Command("index-file")
        {
            Description = "Index a single file and show its symbols (useful for debugging)"
        };
        command.Add(fileArg);
        command.Add(projectOption);
        command.Add(verboseOption);

        command.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            string filePath = parseResult.GetValue(fileArg)!;
            string projectRoot = Path.GetFullPath(parseResult.GetValue(projectOption) ?? ".");
            bool verbose = parseResult.GetValue(verboseOption);

            string absoluteFile = Path.GetFullPath(filePath);
            if (!File.Exists(absoluteFile))
            {
                Console.Error.WriteLine($"Error: File not found: {absoluteFile}");
                return;
            }

            var loggerFactory = LoggerFactory.Create(builder =>
            {
                builder.AddConsole();
                builder.SetMinimumLevel(verbose ? LogLevel.Debug : LogLevel.Warning);
            });

            var registry = new LanguageServerRegistry();
            BuiltInLanguageServers.RegisterAll(registry, loggerFactory);
            AdditionalLanguageServers.RegisterAll(registry, loggerFactory);
            var indexer = new ProjectIndexer(registry, loggerFactory);

            string ext = Path.GetExtension(absoluteFile);
            var language = LanguageExtensions.FromFileExtension(ext);
            Console.WriteLine($"Indexing file '{filePath}' (language: {language?.ToIdentifier() ?? "unknown"}) …");

            var result = await indexer.IndexFileAsync(projectRoot, absoluteFile, ct);

            if (result.IsFailure)
            {
                Console.Error.WriteLine($"Error: {result.Error}");
                return;
            }

            var symbols = result.Value;
            Console.WriteLine($"Successfully indexed file '{filePath}', {symbols.Count} top-level symbols found.");

            if (verbose)
            {
                PrintSymbols(symbols, indent: 0);
            }
        });

        return command;
    }

    private static void PrintSymbols(IReadOnlyList<Lsp.Client.UnifiedSymbolInformation> symbols, int indent)
    {
        string prefix = new(' ', indent * 2);
        foreach (var sym in symbols)
        {
            int startLine = sym.BodyRange?.Start?.Line ?? sym.SelectionRange?.Start?.Line ?? -1;
            Console.WriteLine($"{prefix}{sym.Kind} {sym.Name} (line {startLine + 1})");
            if (sym.Children.Count > 0)
            {
                PrintSymbols(sym.Children, indent + 1);
            }
        }
    }
}
