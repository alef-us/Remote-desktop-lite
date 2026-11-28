namespace RemoteDesktop.Spike.UI;

/// <summary>
/// Non-interactive verification run: <c>RemoteDesktop.Spike.exe --auto [--soak N] [--cycles N] [--report path]</c>.
/// Exit code 0 = no FAIL results, 1 = at least one failure.
/// </summary>
public static class AutoRun
{
    public sealed record Options(int SoakSeconds, int Cycles, string ReportPath)
    {
        public static Options Parse(string[] args)
        {
            int soak = 20, cycles = 10;
            string report = Path.Combine("reports", $"spike-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            for (int i = 0; i < args.Length - 1; i++)
            {
                switch (args[i])
                {
                    case "--soak": soak = int.Parse(args[i + 1]); break;
                    case "--cycles": cycles = int.Parse(args[i + 1]); break;
                    case "--report": report = args[i + 1]; break;
                }
            }
            return new Options(soak, cycles, report);
        }
    }

    public static async Task<int> RunAsync(MainForm form, Options options)
    {
        var results = new List<TestResult>();
        form.SelectPrimaryMonitor();
        form.SetAnimation(true);
        string monitor = form.SelectedMonitor?.ToString() ?? "none";

        bool started = form.StartCapture();
        results.Add(new TestResult("Start capture", started ? TestStatus.Pass : TestStatus.Fail,
            started ? monitor : (form.LastError ?? "unknown error").Replace(Environment.NewLine, " ")));
        if (!started) return Finish(form, options, monitor, results, null, null);

        await Task.Delay(3000);
        results.Add(new TestResult("Frames arrive",
            form.FramesCaptured > 0 ? TestStatus.Pass : TestStatus.Fail, $"frames in 3 s: {form.FramesCaptured}"));

        results.AddRange(await form.RunSelfTestAsync());

        SoakSummary? soak = null;
        if (options.SoakSeconds > 0)
        {
            soak = await form.SoakAsync(options.SoakSeconds);
            results.Add(new TestResult("Soak run", soak.Frames > 0 ? TestStatus.Pass : TestStatus.Fail,
                $"{options.SoakSeconds} s, {soak.Frames} frames"));
        }

        form.StopCapture("Auto run: stopping before cycles.");
        var cycles = await RunCyclesAsync(form, options.Cycles);
        results.Add(new TestResult("Start/stop cycles", cycles.Succeeded == cycles.Cycles ? TestStatus.Pass : TestStatus.Fail,
            $"{cycles.Succeeded}/{cycles.Cycles}"));

        return Finish(form, options, monitor, results, soak, cycles);
    }

    private static async Task<CycleSummary> RunCyclesAsync(MainForm form, int count)
    {
        int ok = 0;
        var problems = new List<string>();
        for (int i = 1; i <= count; i++)
        {
            long before = form.FramesCaptured;
            bool started = form.StartCapture();
            await Task.Delay(1000);
            bool frames = form.FramesCaptured > 0;
            form.StopCapture($"Cycle {i}: stop.");
            if (started && frames && !form.IsCapturing) ok++;
            else problems.Add($"cycle {i}: started={started}, frames={frames}");
            _ = before;
        }
        return new CycleSummary(count, ok, problems.Count == 0 ? "No crashes." : string.Join("; ", problems));
    }

    private static int Finish(MainForm form, Options options, string monitor, List<TestResult> results, SoakSummary? soak, CycleSummary? cycles)
    {
        string path = ReportWriter.Write(options.ReportPath, monitor, results, soak, cycles);
        Console.WriteLine("Report: " + path);
        return results.Any(r => r.Status == TestStatus.Fail) ? 1 : 0;
    }
}
