using System.Diagnostics;
using Haa.Core.Config;

namespace Haa.Core.Runner;

public interface IPostActionSystem
{
    Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default);
    Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default);
    Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default);
    Task CloseSoftwareAsync(CancellationToken ct = default);
    Task ShutdownSystemAsync(CancellationToken ct = default);

    async Task<bool> TrySwitchAndRunProfileAsync(string profileId, CancellationToken ct = default)
    {
        await SwitchAndRunProfileAsync(profileId, ct).ConfigureAwait(false);
        return true;
    }

    async Task<bool> TryCloseSoftwareAsync(CancellationToken ct = default)
    {
        await CloseSoftwareAsync(ct).ConfigureAwait(false);
        return true;
    }
}

public sealed class DefaultPostActionSystem : IPostActionSystem
{
    public Func<string, Task>? OnSwitchProfile { get; init; }
    public Func<string, Task<bool>>? OnSwitchProfileWithResult { get; init; }
    public Action? OnCloseSoftware { get; init; }

    public Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(emulatorPath))
            return Task.CompletedTask;

        var procName = Path.GetFileNameWithoutExtension(emulatorPath);
        if (string.IsNullOrWhiteSpace(procName))
            return Task.CompletedTask;

        foreach (var p in Process.GetProcessesByName(procName))
        {
            try
            {
                if (!p.HasExited)
                    p.CloseMainWindow();
            }
            catch { }
            finally { p.Dispose(); }
        }
        return Task.CompletedTask;
    }

    public Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(programPath) || !File.Exists(programPath))
            return Task.CompletedTask;

        Process.Start(new ProcessStartInfo
        {
            FileName = programPath,
            Arguments = arguments ?? "",
            UseShellExecute = true
        });
        return Task.CompletedTask;
    }

    public Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default)
    {
        if (OnSwitchProfileWithResult is not null)
            return OnSwitchProfileWithResult(profileId);
        return OnSwitchProfile is not null ? OnSwitchProfile(profileId) : Task.CompletedTask;
    }

    public async Task<bool> TrySwitchAndRunProfileAsync(string profileId, CancellationToken ct = default)
    {
        if (OnSwitchProfileWithResult is not null)
            return await OnSwitchProfileWithResult(profileId).ConfigureAwait(false);
        if (OnSwitchProfile is null)
            return false;
        await OnSwitchProfile(profileId).ConfigureAwait(false);
        return true;
    }

    public Task CloseSoftwareAsync(CancellationToken ct = default)
    {
        OnCloseSoftware?.Invoke();
        return Task.CompletedTask;
    }

    public Task<bool> TryCloseSoftwareAsync(CancellationToken ct = default)
    {
        if (OnCloseSoftware is null)
            return Task.FromResult(false);
        OnCloseSoftware();
        return Task.FromResult(true);
    }

    public Task ShutdownSystemAsync(CancellationToken ct = default)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown",
            Arguments = "/s /t 60 /c \"HAA 任务已完成，系统将在 60 秒后关机\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        return Task.CompletedTask;
    }
}

/// <summary>
/// Enforces the HAA post-action combination & mutual-exclusion rules:
/// - CloseController and RunProgram can be combined freely with each other and with an ExitMode.
/// - Setting "None" (DoNothing) clears all checkboxes and sets ExitMode = None.
/// - RunOther / CloseSoftware / Shutdown are mutually exclusive within ExitMode.
/// - SkipOnError suppresses execution when the run ended with errors or user stop.
/// </summary>
public static class PostActionPolicy
{
    public static bool IsDoNothing(PostActionConfig cfg)
        => !cfg.CloseController && !cfg.RunProgram && cfg.ExitMode == PostActionExitMode.None;

    public static void SetDoNothing(PostActionConfig cfg)
    {
        cfg.CloseController = false;
        cfg.RunProgram = false;
        cfg.ExitMode = PostActionExitMode.None;
    }

    public static void SetExitMode(PostActionConfig cfg, PostActionExitMode mode)
    {
        cfg.ExitMode = mode;
    }

    public static async Task<IReadOnlyList<string>> ExecuteNonExitActionsAsync(
        PostActionConfig cfg,
        string? emulatorPath,
        bool runSucceeded,
        IPostActionSystem system,
        CancellationToken ct = default)
    {
        var executed = new List<string>();
        if (IsDoNothing(cfg))
            return executed;

        if (!runSucceeded && cfg.SkipOnError)
            return executed;

        if (cfg.CloseController)
        {
            await system.CloseEmulatorAsync(emulatorPath, ct).ConfigureAwait(false);
            executed.Add("close_controller");
        }

        if (cfg.RunProgram && !string.IsNullOrWhiteSpace(cfg.ProgramPath))
        {
            await system.LaunchProgramAsync(cfg.ProgramPath, cfg.ProgramArgs, ct).ConfigureAwait(false);
            executed.Add("run_program");
        }

        return executed;
    }

    public static async Task<IReadOnlyList<string>> ExecuteExitActionAsync(
        PostActionConfig cfg,
        bool runSucceeded,
        IPostActionSystem system,
        CancellationToken ct = default)
    {
        var executed = new List<string>();
        if (IsDoNothing(cfg))
            return executed;

        if (!runSucceeded && cfg.SkipOnError)
            return executed;

        switch (cfg.ExitMode)
        {
            case PostActionExitMode.RunOther when !string.IsNullOrWhiteSpace(cfg.OtherProfileId):
                if (await system.TrySwitchAndRunProfileAsync(cfg.OtherProfileId, ct).ConfigureAwait(false))
                    executed.Add("run_other");
                break;
            case PostActionExitMode.CloseSoftware:
                if (await system.TryCloseSoftwareAsync(ct).ConfigureAwait(false))
                    executed.Add("close_software");
                break;
            case PostActionExitMode.Shutdown:
                await system.ShutdownSystemAsync(ct).ConfigureAwait(false);
                executed.Add("shutdown");
                break;
        }

        return executed;
    }

    public static async Task<IReadOnlyList<string>> ExecuteAsync(
        PostActionConfig cfg,
        string? emulatorPath,
        bool runSucceeded,
        IPostActionSystem system,
        CancellationToken ct = default)
    {
        var nonExit = await ExecuteNonExitActionsAsync(cfg, emulatorPath, runSucceeded, system, ct).ConfigureAwait(false);
        var exit = await ExecuteExitActionAsync(cfg, runSucceeded, system, ct).ConfigureAwait(false);
        if (exit.Count == 0)
            return nonExit;
        if (nonExit.Count == 0)
            return exit;

        var combined = new List<string>(nonExit.Count + exit.Count);
        combined.AddRange(nonExit);
        combined.AddRange(exit);
        return combined;
    }
}
