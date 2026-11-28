using System.Diagnostics;

namespace Cattobot.Services;

public static class FFmpegProvider
{
    public static Process StartEncodeProcess(string input)
    {
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true
        };

        foreach (var arg in new[]
                 {
                     "-i", input,
                     "-f", BitConverter.IsLittleEndian ? "f32le" : "f32be",
                     "-ar", "48000",
                     "-ac", "2",
                     "pipe:1",
                 })
            startInfo.ArgumentList.Add(arg);

        return Process.Start(startInfo)!;
    }
}