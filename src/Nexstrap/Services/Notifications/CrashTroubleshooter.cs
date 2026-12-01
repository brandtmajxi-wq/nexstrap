using System.IO;
using Nexstrap.Core;

namespace Nexstrap.Services.Notifications;

public sealed record CrashDiagnosis(string Summary, string Advice, string Excerpt);

/// <summary>Looks for a few common clues in Roblox's final log lines; this is guidance, not a confirmed cause.</summary>
public static class CrashTroubleshooter
{
    private const int MaxReadBytes = 64 * 1024;

    public static CrashDiagnosis Analyze(string? logPath, int? exitCode)
    {
        string excerpt = "";
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(Math.Max(0, stream.Length - MaxReadBytes), SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                excerpt = string.Join(Environment.NewLine, reader.ReadToEnd().Split('\n').TakeLast(80)).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        var text = excerpt.ToLowerInvariant();
        if (ContainsAny(text, "out of memory", "memory allocation", "bad_alloc", "c0000017"))
            return Result("CrashHelper.Memory", "CrashHelper.Memory.Advice", excerpt);
        if (ContainsAny(text, "dxgi_error_device_removed", "dxgi_error_device_hung", "vk_error_device_lost", "graphics device lost", "device removed"))
            return Result("CrashHelper.Graphics", "CrashHelper.Graphics.Advice", excerpt);
        if (ContainsAny(text, "failed to load", "could not load", "file not found", "missing file", "invalid version"))
            return Result("CrashHelper.Files", "CrashHelper.Files.Advice", excerpt);
        if (exitCode == unchecked((int)0xC0000005) || exitCode == unchecked((int)0xC0000409))
            return Result("CrashHelper.AppFault", "CrashHelper.AppFault.Advice", excerpt);

        return Result("CrashHelper.Unknown", "CrashHelper.Unknown.Advice", excerpt);
    }

    private static bool ContainsAny(string text, params string[] needles) => needles.Any(text.Contains);

    private static CrashDiagnosis Result(string summaryKey, string adviceKey, string excerpt) =>
        new(Loc.Get(summaryKey), Loc.Get(adviceKey), excerpt);
}
