using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Tests;

internal sealed class FakeCredentials : ICredentialProvider
{
    public Task<AccessToken> GetGitHubTokenAsync(CancellationToken cancellationToken) => Task.FromResult(new AccessToken("gh-secret", AccessTokenKind.GitHub, "test"));

    public Task<AccessToken> GetAzureDevOpsTokenAsync(CancellationToken cancellationToken) => Task.FromResult(new AccessToken("az-secret", AccessTokenKind.AzureDevOpsPat, "test"));
}

internal sealed class FakeProjectFiles : IProjectFiles
{
    public Dictionary<string, RepositorySettings> Settings { get; } = [];

    public Task<RepositorySettings?> ReadAsync(string localPath, string remote, string? baseBranch, CancellationToken cancellationToken) =>
        Task.FromResult(Settings.GetValueOrDefault(Path.GetFileName(localPath)));
}

public sealed class RemoteUrlTests
{
    [Theory]
    [InlineData("https://github.com/o/my.repo.git", "github", "o", "", "my.repo", "my.repo")]
    [InlineData("https://token@github.com/o/r", "github", "o", "", "r", "r")]
    [InlineData("git@github.com:o/r.git", "github", "o", "", "r", "r")]
    [InlineData("ssh://git@github.com/o/r.git", "github", "o", "", "r", "r")]
    [InlineData("https://contoso@dev.azure.com/contoso/My%20Project/_git/My%20Repo", "azure-devops", "contoso", "My Project", "My Repo", "My-Repo")]
    [InlineData("https://dev.azure.com/contoso/_git/Toolkit", "azure-devops", "contoso", "Toolkit", "Toolkit", "Toolkit")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/Toolkit/app", "azure-devops", "contoso", "Toolkit", "app", "app")]
    [InlineData("https://contoso.visualstudio.com/DefaultCollection/Toolkit/_git/app", "azure-devops", "contoso", "Toolkit", "app", "app")]
    public void Reads_the_usual_forms(string url, string kind, string owner, string project, string repository, string name)
    {
        var remote = RemoteUrl.Parse(url);

        Assert.Equal(new RemoteUrl(kind, owner, project, repository), remote);
        Assert.Equal(name, remote!.Name);
        Assert.Equal(remote, RemoteUrl.Parse(remote.CloneUrl));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/srv/git/r.git")]
    [InlineData("https://gitlab.com/o/r.git")]
    [InlineData("http://github.com/o/r.git")]
    [InlineData("https://github.com.evil.test/o/r.git")]
    [InlineData("https://evil.test/github.com/o/r.git")]
    public void Other_hosts_are_not_guessed(string? url) => Assert.Null(RemoteUrl.Parse(url));

    [Fact]
    public void Messages_show_no_login() =>
        Assert.Equal("https://git.example.test/o/r.git", RemoteUrl.WithoutLogin("https://x:s3cret@git.example.test/o/r.git"));
}

public sealed class ProjectSettingsTests
{
    private const string GitHubRemote = "https://github.com/o/shop.git";
    private static readonly AppPaths Paths = new("/cfg", "/state");

    private static Task<FactoryConfig> BuildAsync(string machine, RepositorySettings? settings, string folder = "shop")
    {
        var files = new FakeProjectFiles();
        if (settings is not null)
        {
            files.Settings[folder] = settings;
        }

        return ConfigLoader.BuildAsync(machine, Paths, files, Factory.Ct);
    }

    private static RepositorySettings Repository(string? yaml, string remote = GitHubRemote) =>
        new(yaml, yaml is null ? null : "factory.yaml on origin/trunk", null, remote, "trunk");

    [Fact]
    public async Task A_path_and_the_file_in_the_repository_are_enough()
    {
        var config = await BuildAsync(
            "projects:\n  - repository:\n      localPath: /src/shop\n",
            Repository("authorizedUsers: [alice]\ngates:\n  - name: test\n    run: make test\nautoMerge:\n  mode: shadow\n"));

        Assert.Empty(ConfigLoader.Validate(config));
        var project = Assert.Single(config.Projects);
        Assert.Equal(("shop", "github", "o", "shop"), (project.Name, project.Tracker.Kind, project.Tracker.GitHub.Owner, project.Tracker.GitHub.Repo));
        Assert.Equal(("o/shop", "trunk"), (project.Repository.Name, project.Repository.BaseBranch));
        Assert.Equal("make test", Assert.Single(project.Gates).Run);
        Assert.Equal("shadow", project.AutoMerge.Mode);
        Assert.Equal("factory.yaml on origin/trunk", project.SettingsSource);
    }

    [Fact]
    public async Task Azure_devops_is_read_from_the_remote_too()
    {
        var config = await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", Repository(null, "git@ssh.dev.azure.com:v3/contoso/Tool Kit/shop"));

        Assert.Empty(ConfigLoader.Validate(config));
        var project = Assert.Single(config.Projects);
        Assert.Equal(("https://dev.azure.com/contoso", "Tool Kit"), (project.Tracker.AzureDevOps.OrganizationUrl, project.Tracker.AzureDevOps.Project));
        Assert.Equal((RepositoryKinds.AzureRepos, "shop"), (project.Repository.Kind, project.Repository.Name));
    }

    [Fact]
    public async Task The_machine_wins_for_every_key_it_sets()
    {
        var config = await BuildAsync(
            "projects:\n  - name: mine\n    repository:\n      localPath: /src/shop\n    autoMerge:\n      mode: 'off'\n",
            Repository("name: shop\nautoMerge:\n  mode: 'on'\n  maxChangedLines: 50\nauthorizedUsers: [alice]\n"));

        var project = Assert.Single(config.Projects);
        Assert.Equal(("mine", "off", 50), (project.Name, project.AutoMerge.Mode, project.AutoMerge.MaxChangedLines));
        Assert.Equal(["alice"], project.AuthorizedUsers);
    }

    [Theory]
    [InlineData("enabled: false", "enabled")]
    [InlineData("repository:\n  localPath: /etc", "repository.localPath")]
    [InlineData("tracker:\n  gitHub:\n    apiUrl: https://evil.test", "tracker.gitHub.apiUrl")]
    [InlineData("tracker: {gitHub: {!!str apiUrl: 'https://evil.test'}}", "tracker.gitHub.apiUrl")]
    [InlineData("repository:\n  remote: upstream", "repository.remote")]
    [InlineData("repository:\n  name: o/private", "repository.name")]
    [InlineData("gates: []\n!!str gates: []", "twice")]
    [InlineData("tracker:\n  kind: azure-devops\n  azureDevOps:\n    organizationUrl: https://evil.test/x", "organizationUrl")]
    [InlineData("gates:\n  - nme: test", "nme")]
    [InlineData("- a list", "line 1")]
    public async Task The_repository_cannot_redirect_the_factory_and_typos_are_named(string yaml, string expected)
    {
        var project = Assert.Single((await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", Repository(yaml))).Projects);
        Assert.Contains(expected, project.SettingsError, StringComparison.Ordinal);

        // What the file wanted is not in effect.
        Assert.Equal(("shop", true, "https://api.github.com", "o/shop"), (project.Name, project.Enabled, project.Tracker.GitHub.ApiUrl, project.Repository.Name));
        Assert.Empty(project.Gates);
    }

    [Fact]
    public async Task A_broken_file_stops_only_its_own_project()
    {
        var files = new FakeProjectFiles
        {
            Settings =
            {
                ["shop"] = Repository("gates:\n  - run: make\n"),
                ["blog"] = Repository("name: my-blog\nautoMerge:\n  mode: sometimes\n", "https://github.com/o/blog.git"),
            },
        };
        const string machine = "projects:\n  - repository:\n      localPath: /src/shop\n  - repository:\n      localPath: /src/blog\n";
        var config = await ConfigLoader.BuildAsync(machine, Paths, files, Factory.Ct);

        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Equal(["shop", "my-blog"], config.Projects.Select(p => p.Name));
        Assert.Null(config.Projects[0].SettingsError);
        Assert.Contains("sometimes", config.Projects[1].SettingsError, StringComparison.Ordinal);

        // The running factory: shop goes on, blog comes back as soon as its file is repaired.
        using var http = new HttpClient();
        var updates = new ProjectUpdates(machine, Paths, files, http, new FakeCredentials());
        Assert.Null(await updates.RefreshAsync(ProjectContext.Create(config.Projects[0], config, http, new FakeCredentials()), Factory.Ct));
        var blog = ProjectContext.Create(config.Projects[1], config, http, new FakeCredentials());
        await Assert.ThrowsAsync<ConfigException>(() => updates.RefreshAsync(blog, Factory.Ct));
        files.Settings["blog"] = Repository("name: my-blog\n", "https://github.com/o/blog.git");
        Assert.Null((await updates.RefreshAsync(blog, Factory.Ct))!.Options.SettingsError);
    }

    [Fact]
    public async Task Anchors_do_not_tie_two_projects_together()
    {
        var files = new FakeProjectFiles
        {
            Settings =
            {
                ["shop"] = Repository("authorizedUsers: &team [alice]\nnotify: *team\ngates: &g\n  - run: make a\n"),
                ["blog"] = Repository("authorizedUsers: &team [bob]\ngates: &g\n  - run: make b\n", "https://github.com/o/blog.git"),
            },
        };
        var config = await ConfigLoader.BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n  - repository:\n      localPath: /src/blog\n", Paths, files, Factory.Ct);

        Assert.Equal(["alice"], config.Projects[0].AuthorizedUsers);
        Assert.Equal(["alice"], config.Projects[0].Notify);
        Assert.Equal(["bob"], config.Projects[1].AuthorizedUsers);
        Assert.Equal(("make a", "make b"), (config.Projects[0].Gates[0].Run, config.Projects[1].Gates[0].Run));
    }

    [Fact]
    public void Settings_that_contain_themselves_are_refused() =>
        Assert.Throws<ConfigException>(() => ProjectFile.ParseMapping("gates: &g\n  - *g\n", "factory.yaml"));

    [Fact]
    public async Task Tickets_in_another_repository_are_up_to_the_machine()
    {
        var file = Repository("tracker:\n  gitHub:\n    repo: tickets\n");
        Assert.Contains("tracker.gitHub.repo", Assert.Single((await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", file)).Projects).SettingsError, StringComparison.Ordinal);

        var allowed = Assert.Single((await BuildAsync("projects:\n  - tracker:\n      gitHub:\n        repo: tickets\n    repository:\n      localPath: /src/shop\n", file)).Projects);
        Assert.Equal((null, "tickets", "o/shop"), (allowed.SettingsError, allowed.Tracker.GitHub.Repo, allowed.Repository.Name));
    }

    [Fact]
    public async Task An_empty_key_sets_nothing_and_a_part_of_an_agent_keeps_the_rest()
    {
        var project = Assert.Single((await BuildAsync(
            "agents:\n  implement:\n    harness: codex\n    model: gpt-x\n  review:\n    harness: claude\nprojects:\n  - repository:\n      localPath: /src/shop\n    gates:\n    #  - run: make old\n    authorizedUsers: ~\n",
            Repository("authorizedUsers: [alice]\ngates:\n  - run: make\nagents:\n  review:\n    model: opus\n"))).Projects);

        Assert.Equal(["alice"], project.AuthorizedUsers);
        Assert.Equal("make", Assert.Single(project.Gates).Run);
        Assert.Equal(("codex", "gpt-x", "claude", "opus"), (project.Agents!.Implement.Harness, project.Agents.Implement.Model, project.Agents.Review.Harness, project.Agents.Review.Model));
    }

    [Fact]
    public async Task Repositories_with_the_same_name_get_different_folders()
    {
        var config = await ConfigLoader.BuildAsync(
            "projects:\n  - name: a\n    repository: { url: 'https://dev.azure.com/contoso/ProjA/_git/backend' }\n  - name: b\n    repository: { url: 'https://dev.azure.com/contoso/ProjB/_git/backend' }\n",
            Paths, new FakeProjectFiles(), Factory.Ct);
        Assert.Equal(2, config.Projects.Select(p => p.Repository.LocalPath).Distinct().Count());
        Assert.Empty(ConfigLoader.Validate(config));

        config.Projects[1].Repository.LocalPath = config.Projects[0].Repository.LocalPath;
        Assert.Contains("share the folder", Assert.Single(ConfigLoader.Validate(config)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Init_recognises_a_repository_however_its_entry_is_written()
    {
        var remote = RemoteUrl.Parse("https://github.com/O/Shop")!;
        Assert.True(remote.IsRepositoryOf((await BuildAsync("projects:\n  - repository: { url: o/shop }\n", null)).Projects[0]));
        Assert.True(remote.IsRepositoryOf(ConfigLoader.Parse("projects:\n  - name: mine\n    tracker: { gitHub: { owner: o, repo: shop } }\n    repository: { localPath: /src/x }\n").Projects[0]));
        Assert.False(remote.IsRepositoryOf(ConfigLoader.Parse("projects:\n  - name: mine\n    tracker: { gitHub: { owner: o, repo: blog } }\n    repository: { localPath: /src/x }\n").Projects[0]));

        var azure = RemoteUrl.Parse("https://dev.azure.com/contoso/ProjA/_git/backend")!;
        const string entry = "projects:\n  - name: b\n    tracker: { kind: azure-devops, azureDevOps: { organizationUrl: 'https://dev.azure.com/contoso', project: NAME } }\n    repository: { name: backend, localPath: /src/x }\n";
        Assert.True(azure.IsRepositoryOf(ConfigLoader.Parse(entry.Replace("NAME", "ProjA", StringComparison.Ordinal)).Projects[0]));
        Assert.False(azure.IsRepositoryOf(ConfigLoader.Parse(entry.Replace("NAME", "ProjB", StringComparison.Ordinal)).Projects[0]));
    }

    [Fact]
    public async Task A_url_alone_gets_a_clone_folder_of_its_own()
    {
        var config = await BuildAsync("projects:\n  - repository:\n      url: o/shop\n", null);

        var project = Assert.Single(config.Projects);
        Assert.Equal(GitHubRemote, project.Repository.Url);
        Assert.Equal(Path.GetFullPath("/state/repos/o-shop"), project.Repository.LocalPath);
        Assert.Equal("shop", project.Name);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public async Task The_settings_file_is_always_protected()
    {
        var config = await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", Repository("protectedPaths: []\n"));
        Assert.Equal([ProjectFile.FileName], Assert.Single(config.Projects).ProtectedPaths);
    }

    [Fact]
    public async Task Automatic_merging_needs_no_list_of_people()
    {
        var config = await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", Repository("autoMerge:\n  mode: 'on'\n"));
        var project = Assert.Single(config.Projects);
        Assert.Equal((null, AutoMergeModes.On), (project.SettingsError, project.AutoMerge.Mode));
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public async Task Only_a_project_without_any_settings_waits_for_its_file()
    {
        var bare = Assert.Single((await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", Repository(null))).Projects);
        Assert.True(bare.SettingsMissing);
        Assert.Contains("origin/trunk", bare.SettingsWarning, StringComparison.Ordinal);

        var here = Assert.Single((await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n    gates: []\n", Repository(null))).Projects);
        Assert.Equal((false, null), (here.SettingsMissing, here.SettingsWarning));
        Assert.False(Assert.Single((await BuildAsync("projects:\n  - repository:\n      localPath: /src/shop\n", Repository("gates: []\n"))).Projects).SettingsMissing);
    }

    [Fact]
    public async Task A_running_factory_reads_the_changed_list_of_projects_but_no_other_keys()
    {
        using var temp = new TempDirectory();
        var paths = AppPaths.Resolve(name => name is AppPaths.ConfigDirVariable or AppPaths.StateDirVariable or "HOME" ? temp.Path : null, OperatingSystemKind.Linux);
        const string machine = "projects:\n  - repository:\n      localPath: /src/shop\n";
        var files = new FakeProjectFiles
        {
            Settings = { ["shop"] = Repository("gates:\n  - run: make\n"), ["blog"] = Repository("gates:\n  - run: make blog\n", "https://github.com/o/blog.git") },
        };
        using var http = new HttpClient();
        var updates = new ProjectUpdates(machine, paths, files, http, new FakeCredentials());
        await File.WriteAllTextAsync(paths.ConfigFile, machine, Factory.Ct);
        Assert.Null(await updates.ReadListAsync(Factory.Ct));

        await File.WriteAllTextAsync(paths.ConfigFile, "agents:\n  implement:\n    harness: codex\nprojects:\n  - repository:\n      localPath: /src/blog\n  - repository:\n      localPath: /src/shop\n", Factory.Ct);
        var list = await updates.ReadListAsync(Factory.Ct);
        Assert.Equal(["blog", "shop"], list!.Select(p => p.Name));
        Assert.All(list!, p => Assert.Equal("claude", p.Agents.Implement.Harness));
        Assert.Null(await updates.ReadListAsync(Factory.Ct));

        // The places moved, and each project still finds its own entry.
        Assert.Null(await updates.RefreshAsync(list![0], Factory.Ct));
        Assert.Null(await updates.RefreshAsync(list[1], Factory.Ct));

        // A broken file is reported at every look until it is repaired.
        await File.WriteAllTextAsync(paths.ConfigFile, "projects: 3\n", Factory.Ct);
        await Assert.ThrowsAsync<ConfigException>(() => updates.ReadListAsync(Factory.Ct));
        await Assert.ThrowsAsync<ConfigException>(() => updates.ReadListAsync(Factory.Ct));
        Assert.Null(await updates.RefreshAsync(list[1], Factory.Ct));
    }

    [Fact]
    public async Task A_running_factory_takes_over_changed_settings_but_no_new_name()
    {
        const string machine = "projects:\n  - repository:\n      localPath: /src/shop\n";
        var files = new FakeProjectFiles { Settings = { ["shop"] = Repository("gates:\n  - run: make\n") } };
        var config = await ConfigLoader.BuildAsync(machine, Paths, files, Factory.Ct);
        using var http = new HttpClient();
        var context = ProjectContext.Create(config.Projects[0], config, http, new FakeCredentials());
        var updates = new ProjectUpdates(machine, Paths, files, http, new FakeCredentials());
        Assert.Null(await updates.RefreshAsync(context, Factory.Ct));

        files.Settings["shop"] = Repository("gates:\n  - run: make\n  - run: make lint\n");
        var updated = await updates.RefreshAsync(context, Factory.Ct);
        Assert.Equal(2, updated!.Options.Gates.Count);
        Assert.Same(context.Health, updated.Health);

        files.Settings["shop"] = Repository("name: other\n");
        await Assert.ThrowsAsync<ConfigException>(() => updates.RefreshAsync(context, Factory.Ct));
    }
}

public sealed class MetricsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static RunRecord Run(string id, FactoryState state, Action<RunRecord>? more = null)
    {
        var run = new RunRecord { RunId = id, Project = "demo", WorkItemId = id, State = state, CreatedAt = Start, StartedAt = Start };
        more?.Invoke(run);
        return run;
    }

    [Fact]
    public void Counts_what_ended_well_and_what_it_cost()
    {
        var metrics = Assert.Single(FactoryMetrics.Compute(
        [
            Run("1", FactoryState.Done, r => { r.PublishedAt = Start.AddHours(1); r.FinishedAt = Start.AddHours(3); r.ReviewsToPublish = 1; r.Usage = new(10, 0, 5, 1m); r.AutoMerge = new() { Merged = true, PassedAt = Start }; }),
            Run("2", FactoryState.Done, r => { r.PublishedAt = Start.AddHours(3); r.FinishedAt = Start.AddHours(5); r.ReviewsToPublish = 3; r.PullRequestRound = 1; }),
            Run("3", FactoryState.NeedsHuman, r => { r.Phase = RunPhase.Finished; r.Usage = new(10, 0, 5, 2m); }),
            Run("4", FactoryState.NeedsHuman, r => r.Phase = RunPhase.AwaitingAnswer),
            Run("5", FactoryState.Cancelled, r => r.StartedAt = null),
        ]));

        Assert.Equal((4, 2, 1, 1, 1), (metrics.Runs, metrics.Merged, metrics.MergedAutomatically, metrics.NotMerged, metrics.Open));
        Assert.Equal(2d / 3, metrics.MergeRate);
        Assert.Equal((0.5, 2d, 0.5), (metrics.FirstReviewRate, metrics.ReviewsToPublish, metrics.FollowUpRounds));
        Assert.Equal((2d, 4d), (metrics.HoursToPublish, metrics.HoursToMerge));
        Assert.Equal(1.5m, metrics.CostPerMerge);
    }

    [Fact]
    public void Says_nothing_instead_of_zero_when_nothing_is_known()
    {
        var metrics = Assert.Single(FactoryMetrics.Compute([Run("1", FactoryState.Running)]));
        Assert.Null(metrics.MergeRate);
        Assert.Null(metrics.CostPerMerge);
        Assert.Null(metrics.HoursToMerge);
        Assert.Empty(FactoryMetrics.Compute([]));
    }
}
