using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Storage;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

public sealed class StatsCommand : Command<StatsCommand.Settings>
{
    public sealed class Settings : JsonSettings
    {
        [CommandOption("--days <N>")]
        [Description("Count runs that were created in the last N days.")]
        [DefaultValue(30)]
        public int Days { get; init; } = 30;
    }

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        IReadOnlyList<ProjectMetrics> metrics = File.Exists(paths.DatabaseFile)
            ? FactoryMetrics.Compute(new RunStore(paths.DatabaseFile).Since(DateTimeOffset.UtcNow.AddDays(-Math.Clamp(settings.Days, 1, 3650))))
            : [];
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(metrics, DaemonInfo.Json));
            return 0;
        }

        if (metrics.Count == 0)
        {
            AnsiConsole.MarkupLine($"[grey]No runs in the last {settings.Days} days.[/]");
            return 0;
        }

        foreach (var m in metrics)
        {
            var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
            grid.AddRow("[grey]Runs[/]", $"{m.Runs}: {m.Merged} merged ({m.MergedAutomatically} automatically), {m.NotMerged} not merged, {m.Open} open");
            grid.AddRow("[grey]Merge rate[/]", Percent(m.MergeRate));
            grid.AddRow("[grey]Reviews until published[/]", $"{Number(m.ReviewsToPublish)} on average, {Percent(m.FirstReviewRate)} with the first one");
            grid.AddRow("[grey]Follow-up rounds[/]", $"{Number(m.FollowUpRounds)} per pull request");
            grid.AddRow("[grey]Time[/]", $"{Hours(m.HoursToPublish)} to the pull request, {Hours(m.HoursToMerge)} to the merge (median)");
            grid.AddRow("[grey]Usage[/]", m.Usage is null ? "not reported by the agents" : Describe(m.Usage) + (m.CostPerMerge is { } cost ? $", {Money(cost)} per merge" : ""));
            grid.AddRow("[grey]Automatic merge rules[/]", m.AutoMergePassed == 0 ? "no pull request passed them yet" : $"passed for {m.AutoMergePassed}, wrong for {m.AutoMergeWrong}");
            AnsiConsole.Write(new Panel(grid).Header($"[bold] {Markup.Escape(m.Project)}, last {settings.Days} days [/]").Border(BoxBorder.Rounded).BorderStyle(new Style(Color.Grey)));
        }

        return 0;
    }

    internal static string Describe(AgentUsage usage) =>
        string.Create(CultureInfo.InvariantCulture, $"{usage.InputTokens + usage.CachedInputTokens:N0} tokens in, {usage.OutputTokens:N0} out")
        + (usage.CostUsd is { } cost ? $", {Money(cost)}" : "");

    private static string Money(decimal usd) => string.Create(CultureInfo.InvariantCulture, $"${usd:0.00}");

    private static string Percent(double? value) => value is null ? "–" : string.Create(CultureInfo.InvariantCulture, $"{value * 100:0} %");

    private static string Number(double? value) => value is null ? "–" : string.Create(CultureInfo.InvariantCulture, $"{value:0.0}");

    private static string Hours(double? value) => value is null ? "–" : Cli.Duration(TimeSpan.FromHours(value.Value));
}
