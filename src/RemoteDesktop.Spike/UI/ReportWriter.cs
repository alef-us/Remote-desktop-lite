using System.Text;

namespace RemoteDesktop.Spike.UI;

public sealed record SoakSummary(
    int DurationSeconds, long Frames, double AvgFps, double AgeAvgMs, double AgeMaxMs, double AvgCpuPercent,
    double WorkingSetStartMb, double WorkingSetEndMb, double WorkingSetPeakMb, long Dropped);

public sealed record CycleSummary(int Cycles, int Succeeded, string Detail);

public static class ReportWriter
{
    public static string Write(string path, string monitor, IReadOnlyList<TestResult> results, SoakSummary? soak, CycleSummary? cycles)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Spike report: screen capture and input");
        sb.AppendLine();
        sb.AppendLine($"- Date: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- OS: {Environment.OSVersion.VersionString}; .NET {Environment.Version}");
        sb.AppendLine($"- Monitor: {monitor}");
        sb.AppendLine();
        sb.AppendLine("## Checks");
        sb.AppendLine();
        sb.AppendLine("| Check | Status | Details |");
        sb.AppendLine("|---|---|---|");
        foreach (var r in results)
            sb.AppendLine($"| {r.Name} | {Label(r.Status)} | {r.Detail.Replace("|", "/")} |");

        if (cycles is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Start/stop cycles");
            sb.AppendLine();
            sb.AppendLine($"{cycles.Succeeded} of {cycles.Cycles} succeeded. {cycles.Detail}");
        }

        if (soak is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Soak run (local metrics, not remote-session latency)");
            sb.AppendLine();
            sb.AppendLine($"- Duration: {soak.DurationSeconds} s; frames: {soak.Frames}; average FPS: {soak.AvgFps:F1}; replaced by a newer frame: {soak.Dropped}");
            sb.AppendLine($"- Frame age before preview paint: average {soak.AgeAvgMs:F1} ms, maximum {soak.AgeMaxMs:F1} ms");
            sb.AppendLine($"- Process CPU (average over all cores): {soak.AvgCpuPercent:F1}%");
            sb.AppendLine($"- Memory (working set): start {soak.WorkingSetStartMb:F0} MB, end {soak.WorkingSetEndMb:F0} MB, peak {soak.WorkingSetPeakMb:F0} MB");
            sb.AppendLine("- GPU: not measured.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return Path.GetFullPath(path);
    }

    private static string Label(TestStatus s) => s switch
    {
        TestStatus.Pass => "PASS",
        TestStatus.Fail => "**FAIL**",
        _ => "not verified"
    };
}
