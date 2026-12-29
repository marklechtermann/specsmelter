using System.Text;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using YamlDotNet.RepresentationModel;

namespace SpecSmelter.Core.Setup;

/// <summary>Writes the two files a project needs: <c>factory.yaml</c> in the repository, and its entry in the machine config.</summary>
public static partial class SetupFiles
{
    /// <summary>A commented <c>factory.yaml</c> with what was found about the project.</summary>
    /// <param name="gates">The commands that were found.</param>
    /// <param name="user">The person to name in the file, if known.</param>
    /// <param name="azure">The tickets are in Azure Boards.</param>
    /// <param name="branch">The base branch, if it is not the default one.</param>
    /// <param name="hasCi">CI runs the commands already, so they are only a suggestion.</param>
    public static string FactoryYaml(IReadOnlyList<GateOptions> gates, string? user, bool azure, string? branch = null, bool hasCi = false)
    {
        var b = new StringBuilder();
        b.AppendLine("# Settings of this repository for SpecSmelter (https://github.com/marklechtermann/specsmelter).");
        b.AppendLine("# Every factory that works on this repository reads this file from the base branch,");
        b.AppendLine("# on a laptop as on a server. Agents cannot change it. No secrets belong in here.");
        b.AppendLine();
        b.AppendLine("# Optional: only these people may start the factory, answer agents and release automatic merges.");
        b.AppendLine("# Empty: everybody who may set labels in this repository.");
        b.AppendLine($"authorizedUsers: [{(user is null ? "" : Quote(user))}]");
        b.AppendLine("# People to mention when the factory needs a person.");
        b.AppendLine($"notify: [{(user is null ? "" : Quote(user))}]");
        b.AppendLine();
        b.AppendLine("# What starts the work. false: ready-for-agent alone. true: a person must also set spec-approved");
        b.AppendLine("# on the spec; the factory waits until that is done.");
        b.AppendLine("requireSpecApproval: false");
        b.AppendLine();
        b.AppendLine("# CI checks the draft pull request while the reviews run; both must be green. Gates are optional:");
        b.AppendLine("# commands that SpecSmelter runs itself before it pushes. Use them if there is no CI, or if CI");
        b.AppendLine("# is slow. Each run works in a fresh worktree, so install packages first.");
        if (gates.Count == 0 || hasCi)
        {
            b.AppendLine("gates: []");
            foreach (var gate in gates.DefaultIfEmpty(new GateOptions { Name = "test", Run = "make test" }))
            {
                b.AppendLine($"#  - name: {Quote(gate.Name)}");
                b.AppendLine($"#    run: {Quote(gate.Run)}");
            }
        }
        else
        {
            b.AppendLine("gates:");
            foreach (var gate in gates)
            {
                b.AppendLine($"  - name: {Quote(gate.Name)}");
                b.AppendLine($"    run: {Quote(gate.Run)}");
            }
        }

        b.AppendLine();
        b.AppendLine("# true: reviews start only when CI is green. Slower, but no review is wasted on red CI.");
        b.AppendLine("ciBeforeReview: false");
        b.AppendLine();
        b.AppendLine("# Reviews with a special focus, besides the general one against ticket and spec. Each runs as its");
        b.AppendLine("# own agent, all at the same time, and all must approve. Without paths a review runs for every change.");
        b.AppendLine("# The file .agents/agents/web-api.md on the base branch says what to look for, and with which model.");
        b.AppendLine("# Every review costs tokens in every round.");
        b.AppendLine("# reviews:");
        b.AppendLine("#   - agent: web-api");
        b.AppendLine("#     paths: [src/Api/]");
        b.AppendLine();
        b.AppendLine("# Merging without a person. off: people merge. shadow: SpecSmelter only reports what it would");
        b.AppendLine("# do. on: it merges when a person set the auto-merge signal and every rule passes.");
        b.AppendLine("autoMerge:");
        b.AppendLine("  mode: off");
        b.AppendLine("  # maxChangedLines: 300");
        b.AppendLine("  # sensitivePaths always need a person. A list here replaces the built-in one");
        b.AppendLine("  # (dependencies, project files, migrations, auth, Dockerfiles).");
        b.AppendLine();
        if (branch is not null)
        {
            b.AppendLine("repository:");
            b.AppendLine($"  baseBranch: {Quote(branch)}");
        }
        else
        {
            b.AppendLine("# Only if the default branch of the remote is not the one to work on:");
            b.AppendLine("# repository:");
            b.AppendLine("#   baseBranch: develop");
        }

        if (azure)
        {
            b.AppendLine();
            b.AppendLine("# tracker:");
            b.AppendLine("#   azureDevOps:");
            b.AppendLine("#     areaPath: Toolkit\\Factory      # poll only this area");
            b.AppendLine("#     taskType: Task                 # work item type of a ticket");
            b.AppendLine("#     inProgressState: In Progress   # board state when a run starts");
        }

        return b.ToString().ReplaceLineEndings("\n");
    }

    /// <summary>A new machine config: the commented template with the tools of this machine filled in.</summary>
    public static string MachineConfig(string runner, string implement, string review)
    {
        var text = ConfigLoader.Template();
        text = KindRegex().Replace(text, $"  kind: {runner}", 1);
        text = HarnessRegex("implement").Replace(text, $"${{before}}{implement}", 1);
        return HarnessRegex("review").Replace(text, $"${{before}}{review}", 1);

        static Regex HarnessRegex(string role) => new($@"(?<before>^  {role}:\n    harness: )\S+", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Adds a project to the machine config without touching anything else in the text. Returns null
    /// when the file is written in a way that cannot be extended safely; then a person adds the entry.
    /// </summary>
    public static string? AddProject(string yaml, string url, string? localPath, string? branch = null)
    {
        var text = yaml.ReplaceLineEndings("\n");
        var root = ProjectFile.LoadMapping(text, "config");
        var key = root.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == "projects");
        string added;
        if (key is null)
        {
            added = text.TrimEnd('\n') + (text.Trim().Length > 0 ? "\n\n" : "") + "projects:\n" + Entry(url, localPath, 2, branch);
        }
        else
        {
            var lines = text.Split('\n').ToList();
            var line = (int)key.Start.Line - 1;
            var indent = 2;
            if (root.Children[key] is YamlSequenceNode { Children.Count: > 0 } sequence)
            {
                if (sequence.Style == YamlDotNet.Core.Events.SequenceStyle.Flow)
                {
                    return null;
                }

                indent = (int)sequence.Start.Column - 1;
            }
            else
            {
                lines[line] = EmptyListRegex().Replace(lines[line], "projects:");
            }

            lines.Insert(line + 1, Entry(url, localPath, indent, branch).TrimEnd('\n'));
            added = string.Join('\n', lines);
        }

        return IsOnlyAnAddition(text, added) ? added : null;
    }

    /// <summary>
    /// Takes the entry at <paramref name="position"/> out of the machine config without touching anything
    /// else in the text. Returns null when that is not safe; then a person removes the entry.
    /// </summary>
    public static string? RemoveProject(string yaml, int position)
    {
        var text = yaml.ReplaceLineEndings("\n");
        var root = ProjectFile.LoadMapping(text, "config");
        var key = root.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == "projects");
        if (key is null || root.Children[key] is not YamlSequenceNode sequence || position < 0 || position >= sequence.Children.Count
            || sequence.Style == YamlDotNet.Core.Events.SequenceStyle.Flow)
        {
            return null;
        }

        // The entry ends before the next one, before the next key, or with the file. Comments in front of what follows stay.
        var lines = text.Split('\n').ToList();
        var first = (int)sequence.Children[position].Start.Line - 1;
        var after = position + 1 < sequence.Children.Count
            ? (int)sequence.Children[position + 1].Start.Line - 1
            : root.Children.Keys.Select(k => (int)k.Start.Line - 1).Where(l => l > first).DefaultIfEmpty(lines.Count).Min();
        while (after - 1 > first && (lines[after - 1].Trim().Length == 0 || lines[after - 1].TrimStart().StartsWith('#')))
        {
            after--;
        }

        lines.RemoveRange(first, after - first);
        if (sequence.Children.Count == 1)
        {
            var line = (int)key.Start.Line - 1;
            var rest = EmptyListRegex().Replace(lines[line], "");
            lines[line] = "projects: []" + (rest.StartsWith('#') ? "  " : "") + rest;
        }

        var removed = string.Join('\n', lines);
        return IsOnlyARemoval(text, removed, position) ? removed : null;
    }

    /// <summary>
    /// Sets <c>autoMerge.mode</c> in a <c>factory.yaml</c> to <c>on</c> without touching anything else in
    /// the text. Returns null when that is not safe; then a person changes it.
    /// </summary>
    public static string? SwitchAutoMergeOn(string yaml)
    {
        var text = yaml.ReplaceLineEndings("\n");
        var root = ProjectFile.LoadMapping(text, ProjectFile.FileName);
        var key = root.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == "autoMerge");
        var lines = text.Split('\n').ToList();
        if (key is null)
        {
            lines = [.. text.TrimEnd('\n').Split('\n'), "", "autoMerge:", "  mode: on", ""];
        }
        else if (root.Children[key] is YamlMappingNode { Style: not YamlDotNet.Core.Events.MappingStyle.Flow } options)
        {
            var mode = options.Children.FirstOrDefault(c => c.Key is YamlScalarNode { Value: "mode" }).Value;
            if (mode is null)
            {
                lines.Insert((int)key.Start.Line, new string(' ', (int)options.Start.Column - 1) + "mode: on");
            }
            else
            {
                var line = (int)mode.Start.Line - 1;
                if (mode.End.Line != mode.Start.Line)
                {
                    return null;
                }

                lines[line] = lines[line][..((int)mode.Start.Column - 1)] + "on" + lines[line][((int)mode.End.Column - 1)..];
            }
        }
        else
        {
            return null;
        }

        var changed = string.Join('\n', lines);
        return IsOnlyTheMode(text, changed) ? changed : null;
    }

    private static bool IsOnlyTheMode(string before, string after)
    {
        try
        {
            var changed = ProjectFile.ParseMapping(after, ProjectFile.FileName);
            return ProjectFile.Text(changed, ["autoMerge", "mode"]) == AutoMergeModes.On
                && ProjectFile.Write(WithoutMode(ProjectFile.ParseMapping(before, ProjectFile.FileName))) == ProjectFile.Write(WithoutMode(changed));
        }
        catch (ConfigException)
        {
            return false;
        }

        static YamlMappingNode WithoutMode(YamlMappingNode node)
        {
            if (ProjectFile.Find(node, ["autoMerge"]) is YamlMappingNode options)
            {
                options.Children.Remove(new YamlScalarNode("mode"));
                if (options.Children.Count == 0)
                {
                    node.Children.Remove(new YamlScalarNode("autoMerge"));
                }
            }

            return node;
        }
    }

    public static bool HasReview(YamlMappingNode settings, string agent) =>
        ProjectFile.Find(settings, ["reviews"]) is YamlSequenceNode reviews && reviews.OfType<YamlMappingNode>().Any(r => ProjectFile.Text(r, ["agent"]) == agent);

    /// <summary>
    /// Adds a review to a <c>factory.yaml</c> without touching anything else in the text. Returns null when
    /// that is not safe; then a person adds it.
    /// </summary>
    public static string? AddReview(string yaml, string agent, string path)
    {
        var text = yaml.ReplaceLineEndings("\n");
        var root = ProjectFile.LoadMapping(text, ProjectFile.FileName);
        var key = root.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == "reviews");
        string added;
        if (key is null)
        {
            added = text.TrimEnd('\n') + (text.Trim().Length > 0 ? "\n\n" : "") + "reviews:\n" + ReviewEntry(agent, path, 2);
        }
        else
        {
            var lines = text.Split('\n').ToList();
            var line = (int)key.Start.Line - 1;
            var indent = 2;
            if (root.Children[key] is YamlSequenceNode { Children.Count: > 0 } sequence)
            {
                if (sequence.Style == YamlDotNet.Core.Events.SequenceStyle.Flow)
                {
                    return null;
                }

                indent = (int)sequence.Start.Column - 1;
            }
            else
            {
                lines[line] = EmptyReviewsRegex().Replace(lines[line], "reviews:");
            }

            lines.Insert(line + 1, ReviewEntry(agent, path, indent).TrimEnd('\n'));
            added = string.Join('\n', lines);
        }

        return IsOnlyTheReview(text, added, agent, path) ? added : null;
    }

    /// <summary>The entry as text, also shown to people who have to add it by hand.</summary>
    public static string ReviewEntry(string agent, string path, int indent)
    {
        var pad = new string(' ', indent);
        return $"{pad}- agent: {Quote(agent)}\n{pad}  paths: [{Quote(path)}]\n";
    }

    private static bool IsOnlyTheReview(string before, string after, string agent, string path)
    {
        try
        {
            var changed = ProjectFile.ParseMapping(after, ProjectFile.FileName);
            if (ProjectFile.Find(changed, ["reviews"]) is not YamlSequenceNode { Children: [YamlMappingNode first, ..] } reviews
                || ProjectFile.Text(first, ["agent"]) != agent
                || ProjectFile.Find(first, ["paths"]) is not YamlSequenceNode { Children: [YamlScalarNode only] } || only.Value != path)
            {
                return false;
            }

            reviews.Children.RemoveAt(0);
            return ProjectFile.Write(WithoutEmptyReviews(ProjectFile.ParseMapping(before, ProjectFile.FileName))) == ProjectFile.Write(WithoutEmptyReviews(changed));
        }
        catch (ConfigException)
        {
            return false;
        }

        static YamlMappingNode WithoutEmptyReviews(YamlMappingNode node)
        {
            if (ProjectFile.Find(node, ["reviews"]) is YamlSequenceNode { Children.Count: 0 } or YamlScalarNode)
            {
                node.Children.Remove(new YamlScalarNode("reviews"));
            }

            return node;
        }
    }

    private static bool IsOnlyARemoval(string before, string after, int position)
    {
        try
        {
            var old = ConfigLoader.Parse(before);
            old.Projects.RemoveAt(position);
            return ConfigLoader.Serialize(old) == ConfigLoader.Serialize(ConfigLoader.Parse(after));
        }
        catch (ConfigException)
        {
            return false;
        }
    }

    /// <summary>The entry as text, also shown to people who have to add it by hand.</summary>
    /// <param name="localPath">The clone to use; without one SpecSmelter makes its own.</param>
    /// <param name="branch">The branch to work on, if it is not the default branch of the remote.</param>
    public static string Entry(string url, string? localPath, int indent, string? branch = null)
    {
        var pad = new string(' ', indent);
        return $"{pad}- repository:\n{pad}    url: {Quote(url)}\n" + (localPath is null ? "" : $"{pad}    localPath: {Quote(localPath)}\n")
            + (branch is null ? "" : $"{pad}    baseBranch: {Quote(branch)}\n");
    }

    /// <summary>Writes a path below the home directory with <c>~</c>, so the config works for another user on another machine.</summary>
    public static string Portable(string path, string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var relative = Path.GetRelativePath(home, path);
        return home.Length == 0 || relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? path
            : "~/" + relative.Replace('\\', '/');
    }

    private static bool IsOnlyAnAddition(string before, string after)
    {
        try
        {
            var old = ConfigLoader.Parse(before);
            var changed = ConfigLoader.Parse(after);
            if (changed.Projects.Count != old.Projects.Count + 1)
            {
                return false;
            }

            changed.Projects.RemoveAt(0);
            return ConfigLoader.Serialize(old) == ConfigLoader.Serialize(changed);
        }
        catch (ConfigException)
        {
            return false;
        }
    }

    private static string Quote(string value) =>
        PlainRegex().IsMatch(value) ? value : "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    [GeneratedRegex(@"^  kind: \S+", RegexOptions.Multiline)]
    private static partial Regex KindRegex();

    [GeneratedRegex(@"^projects:\s*(?:\[\s*\]|~|null)?")]
    private static partial Regex EmptyListRegex();

    [GeneratedRegex(@"^reviews:\s*(?:\[\s*\]|~|null)?")]
    private static partial Regex EmptyReviewsRegex();

    /// <summary>Words that YAML reads as plain text, whatever stands around them.</summary>
    [GeneratedRegex(@"^(?!(?:true|false|yes|no|on|off|null)$)[A-Za-z~./][A-Za-z0-9_./~@ -]*(?:://[A-Za-z0-9_./~@%-]+)?(?<! )$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainRegex();
}
