using System.Diagnostics;

namespace Cattobot.Services;

public static class FFmpegProvider
{
    public static Process StartEncodeProcess(string input)
    {
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };

        foreach (var arg in new[]
                 {
                     "-nostdin", "-loglevel", "warning",
                     "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5",
                     "-i", input,
                     "-vn", "-ar", "48000", "-ac", "2", "-f", "s16le", "pipe:1"
                 })
            startInfo.ArgumentList.Add(arg);

        return Process.Start(startInfo)!;
    }
}