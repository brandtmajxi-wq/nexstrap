using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Nexstrap.Services.Maintenance;

/// <summary>Reads public maintenance state and, on the dev copy, dispatches the authenticated GitHub control workflow.</summary>
public sealed class GlobalDowntimeService(HttpClient http, ILogger<GlobalDowntimeService> logger)
{
    private const string StateUrl = "https://raw.githubusercontent.com/brandtmajxi-wq/nexstrap/main/site/maintenance.json";
    private const string Repo = "brandtmajxi-wq/nexstrap";
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private DateTimeOffset _lastCheck;
    private Task? _pollTask;

    public bool IsEnabled { get; private set; }
    public string Message { get; private set; } = "We're making Nexstrap better. We'll be back soon.";
    public string AdminStatus { get; private set; } = "Checking remote maintenance status…";
    public event EventHandler? Changed;

    public void Start()
    {
        _pollTask = PollAsync();
        _ = RefreshAsync(force: true);
    }

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        try
        {
            while (await timer.WaitForNextTickAsync()) await RefreshAsync(force: true);
        }
        catch (OperationCanceledException) { }
    }

    public async Task RefreshAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (!force && DateTimeOffset.UtcNow - _lastCheck < TimeSpan.FromMinutes(2)) return;
        await _checkGate.WaitAsync(cancellationToken);
        try
        {
            if (!force && DateTimeOffset.UtcNow - _lastCheck < TimeSpan.FromMinutes(2)) return;
            using var response = await http.GetAsync(StateUrl + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), cancellationToken);
            response.EnsureSuccessStatusCode();
            var state = await response.Content.ReadFromJsonAsync<MaintenanceState>(cancellationToken: cancellationToken)
                        ?? throw new JsonException("Maintenance status was empty.");
            IsEnabled = state.Enabled;
            Message = string.IsNullOrWhiteSpace(state.Message) ? "We're making Nexstrap better. We'll be back soon." : state.Message;
            AdminStatus = IsEnabled ? "Global maintenance is ON." : "Global maintenance is off.";
            _lastCheck = DateTimeOffset.UtcNow;
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Could not check the global maintenance state; allowing normal use");
            IsEnabled = false; // fail open: an unreachable status file must never lock players out
            AdminStatus = "Status check failed. Normal use remains available.";
            _lastCheck = DateTimeOffset.UtcNow;
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally { _checkGate.Release(); }
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var auth = await RunGhAsync(["auth", "status", "--hostname", "github.com"], cancellationToken);
        if (auth.ExitCode != 0)
            throw new InvalidOperationException("Sign in with GitHub CLI first (gh auth login). The launcher does not store a GitHub token.\n" + auth.Output);

        var priorRun = await RunGhAsync(["run", "list", "--repo", Repo, "--workflow", "downtime.yml", "--limit", "1", "--json", "databaseId"], cancellationToken);
        var priorRunId = ParseLatestRunId(priorRun.Output);

        var dispatch = await RunGhAsync(["workflow", "run", "downtime.yml", "--repo", Repo, "--ref", "main",
            "--field", "enabled=" + enabled.ToString().ToLowerInvariant(), "--field", "message=We're making Nexstrap better. We'll be back soon."], cancellationToken);
        if (dispatch.ExitCode != 0) throw new InvalidOperationException("Could not start the GitHub downtime workflow.\n" + dispatch.Output);
        AdminStatus = "GitHub is applying the change and redeploying the site…";
        Changed?.Invoke(this, EventArgs.Empty);

        string? runId = null;
        for (var i = 0; i < 10 && runId is null; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            var list = await RunGhAsync(["run", "list", "--repo", Repo, "--workflow", "downtime.yml", "--limit", "1", "--json", "databaseId"], cancellationToken);
            if (list.ExitCode == 0 && ParseLatestRunId(list.Output) is { } candidate && candidate != priorRunId) runId = candidate;
        }
        if (runId is null) throw new InvalidOperationException("The workflow was dispatched, but its run could not be found in GitHub Actions.");

        for (var i = 0; i < 90; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var view = await RunGhAsync(["run", "view", runId, "--repo", Repo, "--json", "status,conclusion"], cancellationToken);
            if (view.ExitCode == 0)
            {
                try
                {
                    using var document = JsonDocument.Parse(view.Output);
                    var root = document.RootElement;
                    if (root.GetProperty("status").GetString() == "completed")
                    {
                        if (root.GetProperty("conclusion").GetString() != "success")
                            throw new InvalidOperationException($"The global downtime workflow failed. Run: https://github.com/{Repo}/actions/runs/{runId}");
                        await RefreshAsync(force: true, cancellationToken);
                        return;
                    }
                }
                catch (JsonException) { }
            }
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        }
        throw new TimeoutException($"The global downtime workflow is still running. Check https://github.com/{Repo}/actions");
    }

    public void ReportAdminError(string message)
    {
        AdminStatus = message;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string? ParseLatestRunId(string json)
    {
        try { return JsonDocument.Parse(json).RootElement.EnumerateArray().FirstOrDefault().GetProperty("databaseId").GetInt64().ToString(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    private static async Task<CommandResult> RunGhAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("gh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new CommandResult(process.ExitCode, (await stdout) + (await stderr));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("GitHub CLI (gh) is required to manage global downtime from the dev launcher.", ex);
        }
    }

    private sealed record CommandResult(int ExitCode, string Output);

    private sealed class MaintenanceState
    {
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; set; }
    }
}
