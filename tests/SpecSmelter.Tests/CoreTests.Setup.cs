using SpecSmelter.Core.Checks;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;

namespace SpecSmelter.Tests;

public sealed class SetupTests
{
    private static async Task<string[]> DetectAsync(params (string File, string Content)[] files)
    {
        using var temp = new TempDirectory();
        foreach (var (file, content) in files)
        {
            var path = Path.Combine(temp.Path, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, Factory.Ct);
        }

        return GateDetector.Detect(temp.Path).Select(g => g.Run).ToArray();
    }

    [Fact]
    public async Task Finds_the_commands_of_common_projects()
    {
        Assert.Equal(["dotnet build", "dotnet test"], await DetectAsync(("App.slnx", "")));
        Assert.Equal(["npm ci", "npm run lint", "npm run test"], await DetectAsync(("package.json", """{"scripts":{"test":"vitest","lint":"eslint .","dev":"vite"}}"""), ("package-lock.json", "{}")));
        Assert.Equal(["pnpm install --frozen-lockfile", "pnpm run build"], await DetectAsync(("package.json", """{"scripts":{"build":"tsc","test":"echo \"Error: no test specified\" && exit 1"}}"""), ("pnpm-lock.yaml", "")));
        Assert.Equal(["uv run pytest"], await DetectAsync(("pyproject.toml", "[tool.pytest]"), ("uv.lock", "")));
        Assert.Equal(["cargo test"], await DetectAsync(("Cargo.toml", "")));
        Assert.Equal(["go vet ./...", "go test ./..."], await DetectAsync(("go.mod", "")));
        Assert.Equal(["./mvnw -B verify"], await DetectAsync(("pom.xml", ""), ("mvnw", "")));
        Assert.Equal(["make test"], await DetectAsync(("Makefile", "all:\n\ntest: all\n")));
        Assert.Empty(await DetectAsync(("README.md", "")));
        Assert.Empty(await DetectAsync(("package.json", "{ broken")));
    }

    [Theory]
    [InlineData("alice", false)]
    [InlineData("bob@contoso.com", true)]
    [InlineData(null, false)]
    public void The_project_file_can_be_read_back(string? user, bool azure)
    {
        var text = SetupFiles.FactoryYaml([new GateOptions { Name = "test: all", Run = "npm run test -- --filter 'a b' # x" }], user, azure);
        var node = ProjectFile.ParseMapping(text, "factory.yaml");
        var merged = ProjectFile.Merge(new(), new RepositorySettings(text, "factory.yaml", null, "https://github.com/o/r.git", "trunk"), "factory.yaml");
        var project = ConfigLoader.Parse(ProjectFile.Write(new YamlDotNet.RepresentationModel.YamlMappingNode("projects", new YamlDotNet.RepresentationModel.YamlSequenceNode(merged)))).Projects[0];

        Assert.NotEmpty(node.Children);
        Assert.Equal(user is null ? [] : [user], project.AuthorizedUsers);
        Assert.Equal(("test: all", "npm run test -- --filter 'a b' # x"), (project.Gates[0].Name, project.Gates[0].Run));
        Assert.Equal(AutoMergeModes.Off, project.AutoMerge.Mode);
        Assert.Equal("trunk", project.Repository.BaseBranch);
    }

    [Fact]
    public void A_new_machine_config_names_the_tools_of_the_machine()
    {
        var config = ConfigLoader.Parse(SetupFiles.MachineConfig(RunnerKinds.Headless, "codex", "claude"));

        Assert.Equal((RunnerKinds.Headless, "codex", "claude"), (config.Runner.Kind, config.Agents.Implement.Harness, config.Agents.Review.Harness));
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public async Task Check_names_T3_Code_also_when_the_agents_run_headless()
    {
        var checker = new PrerequisiteChecker(ProcessRunner.Instance, new FakeCredentials());
        var config = new FactoryConfig();
        config.Runner.T3.Executable = "no-such-t3";
        Assert.Equal(CheckStatus.Fail, (await checker.T3CodeAsync(config, Factory.Ct)).Status);

        config.Runner.Kind = RunnerKinds.Headless;
        var missing = await checker.T3CodeAsync(config, Factory.Ct);
        Assert.Equal((CheckStatus.Warn, false), (missing.Status, missing.Blocks));
        Assert.Contains("not installed", missing.Detail, StringComparison.Ordinal);
        Assert.Contains("https://t3.codes", missing.Hint, StringComparison.Ordinal);

        config.Runner.T3.Executable = "git";
        var unused = await checker.T3CodeAsync(config, Factory.Ct);
        Assert.Equal(CheckStatus.Skip, unused.Status);
        Assert.Contains("runner.kind: t3", unused.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("projects: []\n")]
    [InlineData("projects: []   # none yet\nserver:\n  port: 9000\n")]
    [InlineData("projects:\n")]
    [InlineData("server:\n  port: 9000\n")]
    [InlineData("")]
    [InlineData("# mine\nprojects:\n  # the old one\n  - name: old\n    repository:\n      localPath: /src/old\nserver:\n  port: 9000\n")]
    [InlineData("projects:\n- name: old\n  repository: { localPath: /src/old }\n")]
    public void Adds_a_project_and_keeps_every_other_line(string yaml)
    {
        var before = ConfigLoader.Parse(yaml);
        var text = SetupFiles.AddProject(yaml, "https://github.com/o/shop.git", "~/git/my shop");

        Assert.NotNull(text);
        var after = ConfigLoader.Parse(text);
        Assert.Equal(before.Projects.Count + 1, after.Projects.Count);
        Assert.Equal("https://github.com/o/shop.git", after.Projects[0].Repository.Url);
        Assert.EndsWith("my shop", after.Projects[0].Repository.LocalPath, StringComparison.Ordinal);
        Assert.Equal(before.Server.Port, after.Server.Port);
        foreach (var line in yaml.Split('\n').Where(l => l.Contains('#') && !l.StartsWith("projects", StringComparison.Ordinal)))
        {
            Assert.Contains(line, text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0, "# top\nprojects: # mine\n  # about b\n  - repository:\n      url: https://github.com/o/b.git\n\n# end\nserver:\n  port: 1\n")]
    [InlineData(1, "# top\nprojects: # mine\n  - name: a\n    repository:\n      url: https://github.com/o/a.git\n  # about b\n\n# end\nserver:\n  port: 1\n")]
    public void Takes_one_project_out_and_keeps_the_rest(int position, string expected) =>
        Assert.Equal(expected, SetupFiles.RemoveProject(
            "# top\nprojects: # mine\n  - name: a\n    repository:\n      url: https://github.com/o/a.git\n  # about b\n  - repository:\n      url: https://github.com/o/b.git\n\n# end\nserver:\n  port: 1\n", position));

    [Theory]
    [InlineData("projects:\n")]
    [InlineData("projects: # mine\n")]
    public void What_was_added_can_be_removed_again(string head)
    {
        var one = head + "  - repository:\n      url: https://github.com/o/a.git\n";
        var none = SetupFiles.RemoveProject(one, 0);
        Assert.StartsWith("projects: []", none, StringComparison.Ordinal);
        Assert.Empty(ConfigLoader.Parse(none!).Projects);
        Assert.Single(ConfigLoader.Parse(SetupFiles.AddProject(none!, "https://github.com/o/a.git", null)!).Projects);
        Assert.Null(SetupFiles.RemoveProject("projects: [{ name: old }]\n", 0));
    }

    [Fact]
    public void Another_branch_is_written_into_both_files()
    {
        Assert.Equal("develop", ConfigLoader.Parse(SetupFiles.AddProject("projects: []\n", "https://github.com/o/shop.git", null, "develop")!).Projects[0].Repository.BaseBranch);
        Assert.Equal("develop", ProjectFile.Text(ProjectFile.ParseMapping(SetupFiles.FactoryYaml([], "alice", azure: false, "develop"), "factory.yaml"), ["repository", "baseBranch"]));
    }

    [Theory]
    [InlineData("./gradlew build", @".\gradlew build")]
    [InlineData("cd app && ./mvnw -B verify", @"cd app && .\mvnw -B verify")]
    [InlineData("go test ./...", "go test ./...")]
    [InlineData("npm test -- ./src", "npm test -- ./src")]
    public void The_same_gate_starts_the_wrapper_on_windows(string line, string expected) => Assert.Equal(expected, ScriptGate.ForWindows(line));

    [Fact]
    public void Adds_to_the_shipped_template()
    {
        var text = SetupFiles.AddProject(ConfigLoader.Template(), "https://github.com/o/shop.git", "~/git/shop")!;
        Assert.Single(ConfigLoader.Parse(text).Projects);
        Assert.Contains("# Example for GitHub:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Leaves_a_list_in_one_line_to_the_person() =>
        Assert.Null(SetupFiles.AddProject("projects: [{ name: old }]\n", "https://github.com/o/shop.git", "~/git/shop"));

    [Fact]
    public void Paths_below_home_are_written_for_every_user()
    {
        using var temp = new TempDirectory();
        Assert.Equal("~/git/shop", SetupFiles.Portable(Path.Combine(temp.Path, "git", "shop"), temp.Path));
        var outside = Path.Combine(Path.GetDirectoryName(temp.Path)!, "other");
        Assert.Equal(outside, SetupFiles.Portable(outside, temp.Path));
    }

    [Theory]
    [InlineData("dotnet build -warnaserror", "dotnet")]
    [InlineData("  npm ci && npm test", "npm")]
    [InlineData("./gradlew build", null)]
    [InlineData("CI=1 npm test", null)]
    [InlineData("cd web && npm test", null)]
    [InlineData("$TOOL run", null)]
    [InlineData("", null)]
    public void Knows_the_program_a_gate_needs(string line, string? expected) => Assert.Equal(expected, PrerequisiteChecker.GateCommand(line));

    /// <summary>Every complete YAML example in the README has to load, or people copy a mistake.</summary>
    [Fact]
    public async Task The_examples_in_the_readme_are_valid()
    {
        var readme = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(readme, "SpecSmelter.slnx")))
        {
            readme = Path.GetDirectoryName(readme)!;
        }

        var text = (await File.ReadAllTextAsync(Path.Combine(readme, "README.md"), Factory.Ct)).ReplaceLineEndings("\n");
        var examples = text.Split("\n```yaml\n").Skip(1).Select(part => part.Split("\n```")[0]).ToList();
        Assert.True(examples.Count >= 4);
        foreach (var example in examples)
        {
            var isProject = example.StartsWith("# factory.yaml", StringComparison.Ordinal);
            var config = ConfigLoader.Parse(isProject ? "projects:\n  - name: demo\n" + string.Join('\n', example.Split('\n').Select(l => "    " + l)) : example);
            Assert.True(isProject || config.Projects.Count + config.Harnesses.Count > 0, example);
        }

        Assert.Empty(ConfigLoader.Validate(ConfigLoader.Parse(examples.Single(e => e.StartsWith("server:", StringComparison.Ordinal)))));
    }
}
