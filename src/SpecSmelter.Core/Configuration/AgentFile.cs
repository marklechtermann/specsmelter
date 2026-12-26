using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Configuration;

/// <summary>
/// A role for an agent, written by people: <c>.agents/agents/NAME.md</c> in the project's repository. The
/// head says who takes the role, the text says what to do. SpecSmelter reads it and puts the text into the
/// brief, so the same file works with every harness.
/// </summary>
/// <param name="Harness">Null: the harness of <c>agents.review</c>.</param>
/// <param name="Model">Null: the model of <c>agents.review</c>, or the default one of <paramref name="Harness"/>.</param>
public sealed record AgentFile(string? Description, string? Harness, string? Model, string Instructions)
{
    private const string Fence = "---";

    public static string PathOf(string name) => $".agents/agents/{name}.md";

    /// <summary>Reads the version of a branch. A missing or broken file is a <see cref="ConfigException"/> that says what to do.</summary>
    public static async Task<AgentFile> ReadAsync(IGit git, string repository, string revision, string name, CancellationToken cancellationToken)
    {
        var path = PathOf(name);
        var text = await git.HasFileAsync(repository, revision, path, cancellationToken)
            ? await git.ReadFileAsync(repository, revision, path, cancellationToken)
            : null;
        return text is null
            ? throw new ConfigException($"{path} is no file on the base branch. Add it there, or correct 'reviews' in the settings of the project.")
            : Parse(text, name);
    }

    /// <summary>Keys that SpecSmelter does not know are left alone; other tools may use them.</summary>
    public static AgentFile Parse(string text, string name)
    {
        var path = PathOf(name);
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        string? description = null, harness = null, model = null;
        var body = 0;
        if (lines[0].TrimEnd() == Fence)
        {
            var end = Array.FindIndex(lines, 1, l => l.TrimEnd() == Fence);
            if (end < 0)
            {
                throw new ConfigException($"{path}: the head starts with '---' but does not end with it.");
            }

            // The first line counts too, so that a mistake is reported at its place in the file.
            var head = ProjectFile.ParseMapping("\n" + string.Join('\n', lines[1..end]), path);
            if (Value("name") is { } given && given != name)
            {
                throw new ConfigException($"{path}: the name '{given}' in the head is not the name of the file.");
            }

            (description, harness, model) = (Value("description"), Value("harness"), Value("model"));
            body = end + 1;

            string? Value(string key) => ProjectFile.Text(head, [key]) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
        }

        var instructions = string.Join('\n', lines[body..]).Trim();
        return instructions.Length == 0
            ? throw new ConfigException($"{path} has no instructions. Write below the head what the agent has to do.")
            : new AgentFile(description, harness, model, instructions);
    }

    /// <summary>Who takes the role. The model of <paramref name="fallback"/> only fits its own harness.</summary>
    public AgentRef Resolve(AgentRef fallback) => Harness is null || Harness == fallback.Harness
        ? new AgentRef { Harness = fallback.Harness, Model = Model ?? fallback.Model }
        : new AgentRef { Harness = Harness, Model = Model };
}
