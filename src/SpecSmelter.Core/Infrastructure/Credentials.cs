using SpecSmelter.Core.Configuration;

namespace SpecSmelter.Core.Infrastructure;

/// <summary>An access token and how to present it over HTTP and to git.</summary>
public sealed record AccessToken(string Value, AccessTokenKind Kind, string Source, DateTimeOffset? ExpiresAt = null)
{
    public bool IsExpired(TimeProvider time) => ExpiresAt is { } expires && expires <= time.GetUtcNow().AddMinutes(5);

    /// <summary>HTTP authorization header value.</summary>
    public string AuthorizationHeader => Kind switch
    {
        AccessTokenKind.AzureDevOpsPat => "Basic " + Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(":" + Value)),
        _ => "Bearer " + Value,
    };

    /// <summary>Header for <c>git -c http.extraHeader=...</c>.</summary>
    public string GitExtraHeader => Kind switch
    {
        AccessTokenKind.GitHub => "Authorization: Basic " + Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("x-access-token:" + Value)),
        AccessTokenKind.AzureDevOpsPat => "Authorization: Basic " + Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(":" + Value)),
        _ => "Authorization: Bearer " + Value,
    };

    public override string ToString() => $"{Kind} token from {Source}";
}

public enum AccessTokenKind
{
    GitHub,
    AzureDevOpsPat,
    AzureDevOpsEntra,
}

public interface ICredentialProvider
{
    Task<AccessToken> GetGitHubTokenAsync(CancellationToken cancellationToken);

    Task<AccessToken> GetAzureDevOpsTokenAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Resolves credentials without ever storing them: environment variable first, then the logged-in CLI.
/// Tokens are cached in memory only and refreshed before they expire.
/// </summary>
public sealed class CredentialProvider(CredentialOptions options, IProcessRunner processes, TimeProvider time) : ICredentialProvider
{
    /// <summary>The Entra resource id of Azure DevOps.</summary>
    public const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private AccessToken? _gitHub;
    private AccessToken? _azureDevOps;

    public async Task<AccessToken> GetGitHubTokenAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_gitHub is not null && !_gitHub.IsExpired(time))
            {
                return _gitHub;
            }

            var fromEnv = FromEnvironment(options.GitHub.TokenEnv) ?? FromEnvironment("GH_TOKEN") ?? FromEnvironment("GITHUB_TOKEN");
            if (fromEnv is not null)
            {
                return _gitHub = new AccessToken(fromEnv.Value.Value, AccessTokenKind.GitHub, $"${fromEnv.Value.Name}");
            }

            if (options.GitHub.UseGhCli)
            {
                var gh = ProcessRunner.FindOnPath("gh");
                if (gh is not null)
                {
                    var result = await processes.RunAsync(new ProcessSpec { FileName = gh, Arguments = ["auth", "token"], Timeout = TimeSpan.FromSeconds(20) }, cancellationToken);
                    if (result.Success && !string.IsNullOrWhiteSpace(result.StdOut))
                    {
                        // Cache gh tokens for an hour; gh refreshes them itself.
                        return _gitHub = new AccessToken(result.StdOut.Trim(), AccessTokenKind.GitHub, "gh auth token", time.GetUtcNow().AddHours(1));
                    }
                }
            }

            throw new CredentialException($"No GitHub token. Set ${options.GitHub.TokenEnv} or log in with 'gh auth login'.");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AccessToken> GetAzureDevOpsTokenAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_azureDevOps is not null && !_azureDevOps.IsExpired(time))
            {
                return _azureDevOps;
            }

            var fromEnv = FromEnvironment(options.AzureDevOps.PatEnv) ?? FromEnvironment("AZURE_DEVOPS_EXT_PAT");
            if (fromEnv is not null)
            {
                return _azureDevOps = new AccessToken(fromEnv.Value.Value, AccessTokenKind.AzureDevOpsPat, $"${fromEnv.Value.Name}");
            }

            if (options.AzureDevOps.UseAzCli)
            {
                var az = ProcessRunner.FindOnPath("az");
                if (az is not null)
                {
                    var result = await processes.RunAsync(
                        new ProcessSpec
                        {
                            FileName = az,
                            Arguments = ["account", "get-access-token", "--resource", AzureDevOpsResource, "--query", "[accessToken,expiresOn]", "-o", "tsv"],
                            Timeout = TimeSpan.FromSeconds(60),
                        },
                        cancellationToken);
                    if (result.Success && !string.IsNullOrWhiteSpace(result.StdOut))
                    {
                        var lines = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        DateTimeOffset? expires = lines.Length > 1 && DateTimeOffset.TryParse(lines[1], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var e)
                            ? e
                            : time.GetUtcNow().AddMinutes(30);
                        return _azureDevOps = new AccessToken(lines[0], AccessTokenKind.AzureDevOpsEntra, "az account get-access-token", expires);
                    }
                }
            }

            throw new CredentialException($"No Azure DevOps credential. Set ${options.AzureDevOps.PatEnv} or log in with 'az login'.");
        }
        finally
        {
            _lock.Release();
        }
    }

    private static (string Name, string Value)? FromEnvironment(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : (name, value.Trim());
    }
}

public sealed class CredentialException(string message) : Exception(message);
