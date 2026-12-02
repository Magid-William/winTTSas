using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace WinTtsAs.Core;

/// <summary>What a ducked or paused run changed, kept on disk until it is undone.</summary>
internal sealed class WhilePlayingState
{
    public string Mode { get; set; } = "";
    public List<DuckedSessionState> Ducked { get; set; } = new();
    public List<string> Paused { get; set; } = new();
}

internal sealed class DuckedSessionState
{
    public string Session { get; set; } = "";
    public float Volume { get; set; }
}

internal static class WhilePlayingStateStore
{
    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    /// <summary>True when an earlier run left other audio ducked or paused.</summary>
    public static bool HasPending
    {
        get
        {
            try
            {
                return File.Exists(AppPaths.WhilePlayingFile);
            }
            catch
            {
                return false;
            }
        }
    }

    public static void Save(WhilePlayingState state)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LocalDir);
                File.WriteAllText(
                    AppPaths.WhilePlayingFile,
                    JsonSerializer.Serialize(state, Options));
            }
            catch
            {
                // The recovery file is a convenience, never a requirement.
            }
        }
    }

    public static WhilePlayingState? Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(AppPaths.WhilePlayingFile))
                {
                    return null;
                }

                var state = JsonSerializer.Deserialize<WhilePlayingState>(
                    File.ReadAllText(AppPaths.WhilePlayingFile),
                    Options);

                if (state is null)
                {
                    return null;
                }

                state.Ducked ??= new List<DuckedSessionState>();
                state.Paused ??= new List<string>();
                return state;
            }
            catch
            {
                return null;
            }
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            try
            {
                File.Delete(AppPaths.WhilePlayingFile);
            }
            catch
            {
                // best effort
            }
        }
    }
}
