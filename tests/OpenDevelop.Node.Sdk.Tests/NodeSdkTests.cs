using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace OpenDevelop.Node.Sdk.Tests;

/// <summary>
/// Builds sample projects with the SDK through the real dotnet/MSBuild. The package manager is a fake script on
/// NodeToolsPath that logs its arguments, so the tests need neither the network nor Node.
/// </summary>
public sealed class NodeSdkTests : IDisposable
{
	static readonly string SdkDirectory = typeof(NodeSdkTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
		.Single(a => a.Key == "NodeSdkDirectory").Value!;

	readonly string root = Path.Combine(Path.GetTempPath(), "OpenDevelop.Node.Sdk.Tests", Guid.NewGuid().ToString("N"));
	readonly string tools;
	readonly string log;

	public NodeSdkTests()
	{
		tools = Path.Combine(root, "tools");
		log = Path.Combine(root, "pm.log");
		Directory.CreateDirectory(tools);
		foreach (string name in new[] { "npm", "pnpm", "yarn", "bun" })
			WriteFakePackageManager(name);
	}

	public void Dispose()
	{
		try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
	}

	void WriteFakePackageManager(string name)
	{
		if (OperatingSystem.IsWindows()) {
			File.WriteAllText(Path.Combine(tools, name + ".cmd"), $"""
				@echo off
				echo {name} %*>> "%FAKE_PM_LOG%"
				if "%1"=="--version" echo 1.0.0
				if "%1"=="install" if not exist node_modules mkdir node_modules
				if "%1"=="run" if "%2"=="build" (if not exist dist mkdir dist) & (echo built> dist\index.js)
				exit /b 0
				""".Replace("\n", "\r\n"));
			return;
		}
		string path = Path.Combine(tools, name);
		File.WriteAllText(path, $$"""
			#!/bin/sh
			echo "{{name}} $*" >> "$FAKE_PM_LOG"
			case "$1" in
			  --version) echo 1.0.0;;
			  install) mkdir -p node_modules;;
			  run) if [ "$2" = build ]; then mkdir -p dist; echo built > dist/index.js; fi;;
			esac
			exit 0
			""");
		File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
	}

	string CreateProject(string name = "client", string packageJson = """
		{
		  "name": "client",
		  "scripts": {
		    "dev": "vite --port '5173' }",
		    "build": "vite build",
		    "clean": "rimraf dist"
		  }
		}
		""", string properties = "")
	{
		string directory = Path.Combine(root, name);
		Directory.CreateDirectory(Path.Combine(directory, "src"));
		if (packageJson != null)
			File.WriteAllText(Path.Combine(directory, "package.json"), packageJson);
		File.WriteAllText(Path.Combine(directory, "src", "main.ts"), "export {};\n");
		string project = Path.Combine(directory, name + ".nodeproj");
		// The Import form is what <Project Sdk="OpenDevelop.Node.Sdk"> expands to once a resolver finds the SDK.
		File.WriteAllText(project, $"""
			<Project>
			  <Import Project="{Path.Combine(SdkDirectory, "Sdk.props")}" />
			  <PropertyGroup>{properties}</PropertyGroup>
			  <Import Project="{Path.Combine(SdkDirectory, "Sdk.targets")}" />
			</Project>
			""");
		return project;
	}

	sealed record Result(int ExitCode, string Output);

	Result Dotnet(params string[] arguments)
	{
		string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host
			: Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet";
		var start = new ProcessStartInfo(dotnet) {
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			WorkingDirectory = root,
		};
		foreach (string argument in arguments)
			start.ArgumentList.Add(argument);
		start.ArgumentList.Add("-nodeReuse:false");
		start.Environment["FAKE_PM_LOG"] = log;
		start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
		start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
		using var process = Process.Start(start)!;
		var error = process.StandardError.ReadToEndAsync();
		string output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();
		return new Result(process.ExitCode, output + error.Result);
	}

	Result Build(string project, params string[] extra)
		=> Dotnet(new[] { "build", project, "-v:m", "-p:NodeToolsPath=" + tools }.Concat(extra).ToArray());

	/// <summary>The package manager calls since the last read, without the --version probe.</summary>
	List<string> TakeCalls()
	{
		if (!File.Exists(log))
			return new List<string>();
		var calls = File.ReadAllLines(log).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.EndsWith("--version", StringComparison.Ordinal)).ToList();
		File.Delete(log);
		return calls;
	}

	static void AssertSucceeded(Result result) => Assert.True(result.ExitCode == 0, result.Output);

	Dictionary<string, string> Properties(string project, params string[] names)
	{
		var arguments = new List<string> { "msbuild", project };
		arguments.AddRange(names.Select(n => "-getProperty:" + n));
		var result = Dotnet(arguments.ToArray());
		AssertSucceeded(result);
		// One property prints its bare value; several print JSON.
		if (names.Length == 1)
			return new Dictionary<string, string> { [names[0]] = result.Output.Trim() };
		using var json = JsonDocument.Parse(result.Output.Substring(result.Output.IndexOf('{')));
		return json.RootElement.GetProperty("Properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
	}

	[Fact]
	public void Build_InstallsThenBuilds_AndAnUnchangedProjectRunsNeither()
	{
		string project = CreateProject();

		AssertSucceeded(Build(project));
		Assert.Equal(new[] { "npm install", "npm run build" }, TakeCalls());
		Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "dist", "index.js")));

		AssertSucceeded(Build(project));
		Assert.Empty(TakeCalls());
	}

	[Fact]
	public void Build_RerunsOnlyTheStepWhoseInputsChanged()
	{
		string project = CreateProject();
		string directory = Path.GetDirectoryName(project)!;
		AssertSucceeded(Build(project));
		TakeCalls();

		File.SetLastWriteTimeUtc(Path.Combine(directory, "src", "main.ts"), DateTime.UtcNow.AddSeconds(5));
		AssertSucceeded(Build(project));
		Assert.Equal(new[] { "npm run build" }, TakeCalls());

		Directory.Delete(Path.Combine(directory, "dist"), true);
		AssertSucceeded(Build(project));
		Assert.Equal(new[] { "npm run build" }, TakeCalls());

		Directory.Delete(Path.Combine(directory, "node_modules"), true);
		AssertSucceeded(Build(project));
		Assert.Equal(new[] { "npm install", "npm run build" }, TakeCalls());

		File.SetLastWriteTimeUtc(Path.Combine(directory, "package.json"), DateTime.UtcNow.AddSeconds(10));
		AssertSucceeded(Build(project));
		Assert.Equal(new[] { "npm install", "npm run build" }, TakeCalls());
	}

	[Fact]
	public void Build_HonoursShouldRunNpmInstallAndShouldRunBuildScript()
	{
		string project = CreateProject(properties: "<ShouldRunNpmInstall>false</ShouldRunNpmInstall><ShouldRunBuildScript>false</ShouldRunBuildScript>");

		AssertSucceeded(Build(project));

		Assert.Empty(TakeCalls());
	}

	[Fact]
	public void Clean_RunsTheCleanScriptAndDeletesTheOutputFolder()
	{
		string project = CreateProject();
		string directory = Path.GetDirectoryName(project)!;
		AssertSucceeded(Build(project));
		TakeCalls();

		AssertSucceeded(Dotnet("clean", project, "-v:m", "-p:NodeToolsPath=" + tools));

		Assert.Equal(new[] { "npm run clean" }, TakeCalls());
		Assert.False(Directory.Exists(Path.Combine(directory, "dist")));
		Assert.True(File.Exists(Path.Combine(directory, "src", "main.ts")));
	}

	[Theory]
	[InlineData("..")]
	[InlineData(".")]
	[InlineData("")]
	public void Clean_NeverDeletesAFolderOutsideTheProject(string outputFolder)
	{
		string project = CreateProject(packageJson: """{ "scripts": {} }""", properties: $"<BuildOutputFolder>{outputFolder}</BuildOutputFolder>");
		string directory = Path.GetDirectoryName(project)!;

		AssertSucceeded(Dotnet("clean", project, "-v:m", "-p:NodeToolsPath=" + tools));

		Assert.True(File.Exists(project));
		Assert.True(File.Exists(Path.Combine(directory, "src", "main.ts")));
		Assert.True(Directory.Exists(tools));
	}

	[Fact]
	public void MissingPackageManager_FailsWithOneClearError()
	{
		string project = CreateProject(properties: "<NodePackageManager>odnode-missing-pm</NodePackageManager>");

		var result = Build(project);

		Assert.NotEqual(0, result.ExitCode);
		Assert.Contains("ODNODE001", result.Output);
		Assert.Contains("odnode-missing-pm", result.Output);
	}

	[Fact]
	public void Defaults_ComeFromPackageJsonScripts()
	{
		string project = CreateProject();

		var properties = Properties(project, "NodePackageManager", "BuildCommand", "StartupCommand", "CleanCommand", "TestCommand", "DefaultProjectTypeGuid", "OutputType");

		Assert.Equal("npm", properties["NodePackageManager"]);
		Assert.Equal("npm run build", properties["BuildCommand"]);
		// "dev" has a quote and a brace in its command; the pattern still finds the scripts after it.
		Assert.Equal("npm run dev", properties["StartupCommand"]);
		Assert.Equal("npm run clean", properties["CleanCommand"]);
		Assert.Equal("", properties["TestCommand"]);
		Assert.Equal("{3DE54B07-0B80-49DB-AA9F-D3A7E376647A}", properties["DefaultProjectTypeGuid"]);
		// An IDE offers only executable projects as startup projects.
		Assert.Equal("Exe", properties["OutputType"]);
	}

	[Fact]
	public void Defaults_PreferStartThenDevThenServer_AndCompileWithoutBuild()
	{
		string project = CreateProject(packageJson: """
			{ "scripts": { "server": "node server.js", "compile": "tsc", "start": "node index.js", "test": "vitest" } }
			""");

		var properties = Properties(project, "BuildCommand", "StartupCommand", "TestCommand");

		Assert.Equal("npm run compile", properties["BuildCommand"]);
		Assert.Equal("npm run start", properties["StartupCommand"]);
		Assert.Equal("npm run test", properties["TestCommand"]);
	}

	[Fact]
	public void Defaults_IgnoreANameOutsideTheScriptsObject()
	{
		string project = CreateProject(packageJson: """
			{ "config": { "build": "x" }, "scripts": { "lint": "eslint ." }, "dev": "y" }
			""");

		var properties = Properties(project, "BuildCommand", "StartupCommand");

		Assert.Equal("", properties["BuildCommand"]);
		Assert.Equal("", properties["StartupCommand"]);
	}

	[Theory]
	[InlineData("""{ "packageManager": "pnpm@9.1.0", "scripts": { "build": "vite build" } }""", null, "pnpm")]
	[InlineData("""{ "packageManager": "yarn@4.0.0" }""", "package-lock.json", "yarn")]
	[InlineData("""{ "scripts": {} }""", "pnpm-lock.yaml", "pnpm")]
	[InlineData("""{ "scripts": {} }""", "yarn.lock", "yarn")]
	[InlineData("""{ "scripts": {} }""", "bun.lock", "bun")]
	[InlineData("""{ "scripts": {} }""", "bun.lockb", "bun")]
	[InlineData("""{ "scripts": {} }""", null, "npm")]
	public void PackageManager_ComesFromTheFieldThenTheLockFile(string packageJson, string? lockFile, string expected)
	{
		string project = CreateProject(packageJson: packageJson);
		if (lockFile != null)
			File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, lockFile), "");

		Assert.Equal(expected, Properties(project, "NodePackageManager")["NodePackageManager"]);
	}

	[Fact]
	public void PackageManager_RunsTheDetectedTool()
	{
		string project = CreateProject(packageJson: """{ "packageManager": "pnpm@9.1.0", "scripts": { "build": "vite build" } }""");

		AssertSucceeded(Build(project));

		Assert.Equal(new[] { "pnpm install", "pnpm run build" }, TakeCalls());
	}

	[Fact]
	public void Items_AreTheProjectFolderWithoutDependenciesOutputAndIntermediates()
	{
		string project = CreateProject();
		string directory = Path.GetDirectoryName(project)!;
		foreach (string file in new[] { "node_modules/a/index.js", "packages/x/node_modules/b/index.js", "dist/index.js", "obj/x.txt",
			"bin/y.txt", ".git/HEAD", ".vscode/launch.json", "public/favicon.svg" }) {
			string path = Path.Combine(directory, file);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, "");
		}

		var result = Dotnet("msbuild", project, "-getItem:None");
		AssertSucceeded(result);
		using var json = JsonDocument.Parse(result.Output.Substring(result.Output.IndexOf('{')));
		var items = json.RootElement.GetProperty("Items").GetProperty("None").EnumerateArray()
			.Select(i => i.GetProperty("Identity").GetString()!.Replace('\\', '/')).OrderBy(i => i, StringComparer.Ordinal).ToArray();

		Assert.Equal(new[] { ".vscode/launch.json", "package.json", "public/favicon.svg", "src/main.ts" }, items);
	}

	[Fact]
	public void ReferencingDotNetProject_BuildsTheNodeProjectFirst()
	{
		string client = CreateProject();
		string server = Path.Combine(root, "server", "server.csproj");
		Directory.CreateDirectory(Path.GetDirectoryName(server)!);
		File.WriteAllText(Path.Combine(root, "server", "Program.cs"), "System.Console.WriteLine();\n");
		File.WriteAllText(server, """
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
			  <ItemGroup><ProjectReference Include="../client/client.nodeproj" ReferenceOutputAssembly="false" /></ItemGroup>
			</Project>
			""");
		// An .slnx names the type of a project whose extension the solution parser does not know, as `dotnet sln add` writes it.
		string solution = Path.Combine(root, "app.slnx");
		File.WriteAllText(solution, """
			<Solution>
			  <Project Path="client/client.nodeproj" Type="3de54b07-0b80-49db-aa9f-d3a7e376647a" />
			  <Project Path="server/server.csproj" />
			</Solution>
			""");

		var restore = Dotnet("restore", solution, "-v:m");
		AssertSucceeded(restore);
		// A project NuGet cannot restore would be reported as NU1503.
		Assert.DoesNotContain("NU1503", restore.Output);

		// The IDE resolves every project's references; this one has none and must not fail.
		AssertSucceeded(Dotnet("msbuild", client, "-t:ResolveReferences", "-v:m"));

		var build = Build(server);
		AssertSucceeded(build);
		Assert.Equal(new[] { "npm install", "npm run build" }, TakeCalls());
		Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(client)!, "dist", "index.js")));

		var solutionBuild = Build(solution);
		AssertSucceeded(solutionBuild);
		Assert.Contains(" 0 Warning(s)", solutionBuild.Output);
	}
}
