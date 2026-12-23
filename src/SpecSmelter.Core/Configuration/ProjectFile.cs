using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace SpecSmelter.Core.Configuration;

/// <summary>What a clone tells about its project.</summary>
/// <param name="Yaml">The content of <c>factory.yaml</c>, if there is one.</param>
/// <param name="Source">Where it was read, for people.</param>
/// <param name="Warning">Something about it that a person should fix.</param>
public sealed record RepositorySettings(string? Yaml, string? Source, string? Warning, string? RemoteUrl, string? DefaultBranch);

public interface IProjectFiles
{
    /// <summary>Reads the project settings of a clone, or null when there is no clone at the path.</summary>
    Task<RepositorySettings?> ReadAsync(string localPath, string remote, string? baseBranch, CancellationToken cancellationToken);
}

/// <summary>
/// The project settings that live in the repository (<c>factory.yaml</c>): gates, rules, people. Every
/// machine that runs a factory for the repository reads the same file. The machine config names the
/// repository and wins for every key it sets itself.
/// </summary>
public static class ProjectFile
{
    public const string FileName = "factory.yaml";

    /// <summary>
    /// Keys that only the machine config may set: where files live on this machine, which remote of the
    /// clone counts, and which server receives the token.
    /// </summary>
    private static readonly string[][] MachineOnly =
    [
        ["enabled"],
        ["repository", "localPath"],
        ["repository", "url"],
        ["repository", "remote"],
        ["tracker", "gitHub", "apiUrl"],
        ["tracker", "gitHub", "webUrl"],
    ];

    /// <summary>Lays the machine's entry over the settings of the repository and fills in what the git remote tells.</summary>
    public static YamlMappingNode Merge(YamlMappingNode machine, RepositorySettings settings, string source)
    {
        var merged = settings.Yaml is null ? new YamlMappingNode() : ParseMapping(settings.Yaml, source);
        foreach (var path in MachineOnly)
        {
            if (Find(merged, path) is not null)
            {
                throw new ConfigException($"{source}: '{string.Join('.', path)}' belongs into the machine config, not into the repository.");
            }
        }

        var remote = RemoteUrl.Parse(settings.RemoteUrl) ?? RemoteUrl.Parse(Text(machine, ["repository", "url"]));
        CheckTarget(merged, machine, remote, source);
        Overlay(merged, machine);

        if (remote is not null)
        {
            SetDefault(merged, ["name"], remote.Name);
            SetDefault(merged, ["tracker", "kind"], remote.TrackerKind);
            if (Text(merged, ["tracker", "kind"]) == TrackerKinds.GitHub)
            {
                if (remote.TrackerKind == TrackerKinds.GitHub)
                {
                    SetDefault(merged, ["tracker", "gitHub", "owner"], remote.Owner);
                    SetDefault(merged, ["tracker", "gitHub", "repo"], remote.Repository);
                }
            }
            else if (remote.TrackerKind == TrackerKinds.AzureDevOps)
            {
                SetDefault(merged, ["tracker", "azureDevOps", "organizationUrl"], remote.OrganizationUrl);
                SetDefault(merged, ["tracker", "azureDevOps", "project"], remote.Project);
            }

            SetDefault(merged, ["repository", "kind"], remote.TrackerKind == TrackerKinds.GitHub ? RepositoryKinds.GitHub : RepositoryKinds.AzureRepos);
            SetDefault(merged, ["repository", "name"], remote.TrackerKind == TrackerKinds.GitHub ? $"{remote.Owner}/{remote.Repository}" : remote.Repository);
        }

        if (settings.DefaultBranch is not null)
        {
            SetDefault(merged, ["repository", "baseBranch"], settings.DefaultBranch);
        }

        return merged;
    }

    /// <summary>
    /// The token of the machine may reach more than this repository. So the repository's own file cannot
    /// name another one; only the machine config can, for example for tickets that live elsewhere.
    /// </summary>
    private static void CheckTarget(YamlMappingNode file, YamlMappingNode machine, RemoteUrl? remote, string source)
    {
        var gitHub = remote?.TrackerKind == TrackerKinds.GitHub ? remote : null;
        var azure = remote?.TrackerKind == TrackerKinds.AzureDevOps ? remote : null;
        (string[] Path, string? Allowed)[] targets =
        [
            (["repository", "name"], gitHub is not null ? $"{gitHub.Owner}/{gitHub.Repository}" : azure?.Repository),
            (["tracker", "gitHub", "owner"], gitHub?.Owner),
            (["tracker", "gitHub", "repo"], gitHub?.Repository),
            (["tracker", "azureDevOps", "organizationUrl"], azure?.OrganizationUrl),
            (["tracker", "azureDevOps", "project"], azure?.Project),
        ];
        foreach (var (path, allowed) in targets)
        {
            if (Text(file, path) is { } value && Text(machine, path) is null && !string.Equals(value.TrimEnd('/'), allowed, StringComparison.OrdinalIgnoreCase))
            {
                throw new ConfigException($"{source}: '{string.Join('.', path)}: {value}' is not the repository of the git remote. Leave it out, or set it in the machine config if it is meant.");
            }
        }
    }

    public static YamlMappingNode ParseMapping(string yaml, string source) => (YamlMappingNode)Plain(LoadMapping(yaml, source), source);

    /// <summary>The nodes as they stand in the text, with their positions. Only to edit the text; settings go through <see cref="ParseMapping"/>.</summary>
    public static YamlMappingNode LoadMapping(string yaml, string source)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException ex)
        {
            throw new ConfigException($"{source} (line {ex.Start.Line}, column {ex.Start.Column}): {ex.InnerException?.Message ?? ex.Message}");
        }

        return stream.Documents.Count == 0 ? new YamlMappingNode()
            : stream.Documents[0].RootNode switch
            {
                YamlMappingNode mapping => mapping,
                YamlScalarNode { Value: null or "" } => new YamlMappingNode(),
                _ => throw new ConfigException($"{source} (line 1): expected settings of the form 'key: value'."),
            };
    }

    /// <summary>
    /// A copy with keys and values only. Tags would hide a key from the checks here while the reader still
    /// accepts it, and anchors would tie together what comes from different files.
    /// </summary>
    private static YamlNode Plain(YamlNode root, string source)
    {
        var budget = 20_000;
        return Copy(root, 0);

        YamlNode Copy(YamlNode node, int depth)
        {
            if (depth > 40 || --budget < 0)
            {
                throw new ConfigException($"{source}: too deep or too large for settings.");
            }

            switch (node)
            {
                case YamlMappingNode mapping:
                    var copy = new YamlMappingNode();
                    foreach (var (key, value) in mapping.Children)
                    {
                        if (key is not YamlScalarNode { Value: { } name })
                        {
                            throw new ConfigException($"{source} (line {key.Start.Line}): expected settings of the form 'key: value'.");
                        }

                        if (!copy.Children.TryAdd(new YamlScalarNode(name), Copy(value, depth + 1)))
                        {
                            throw new ConfigException($"{source} (line {key.Start.Line}): '{name}' is there twice.");
                        }
                    }

                    return copy;
                case YamlSequenceNode sequence:
                    return new YamlSequenceNode(sequence.Children.Select(c => Copy(c, depth + 1)));
                case YamlScalarNode scalar:
                    return new YamlScalarNode(scalar.Value) { Style = scalar.Style };
                default:
                    throw new ConfigException($"{source} (line {node.Start.Line}): cannot be read.");
            }
        }
    }

    public static string Write(YamlNode root)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    public static string? Text(YamlMappingNode node, string[] path) => (Find(node, path) as YamlScalarNode)?.Value is { Length: > 0 } text ? text : null;

    public static YamlNode? Find(YamlMappingNode node, string[] path)
    {
        YamlNode? current = node;
        foreach (var key in path)
        {
            if (current is not YamlMappingNode mapping || !mapping.Children.TryGetValue(new YamlScalarNode(key), out current))
            {
                return null;
            }
        }

        return current;
    }

    private static void Overlay(YamlMappingNode target, YamlMappingNode source)
    {
        foreach (var (key, value) in source.Children)
        {
            if (IsEmpty(value))
            {
                // "gates:" with nothing but comments below it sets nothing.
                continue;
            }

            if (value is YamlMappingNode from && target.Children.TryGetValue(key, out var existing) && existing is YamlMappingNode into)
            {
                Overlay(into, from);
            }
            else
            {
                target.Children[key] = value;
            }
        }
    }

    private static bool IsEmpty(YamlNode node) =>
        node is YamlScalarNode { Style: ScalarStyle.Any or ScalarStyle.Plain, Value: null or "" or "~" or "null" };

    public static void SetDefault(YamlMappingNode node, string[] path, string value)
    {
        if (Text(node, path) is not null)
        {
            return;
        }

        var current = node;
        foreach (var key in path[..^1])
        {
            if (current.Children.TryGetValue(new YamlScalarNode(key), out var next) && next is YamlMappingNode mapping)
            {
                current = mapping;
            }
            else
            {
                var created = new YamlMappingNode();
                current.Children[new YamlScalarNode(key)] = created;
                current = created;
            }
        }

        current.Children[new YamlScalarNode(path[^1])] = new YamlScalarNode(value);
    }
}
