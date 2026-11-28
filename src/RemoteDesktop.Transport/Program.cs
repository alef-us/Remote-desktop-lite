namespace RemoteDesktop.Transport;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("host" or "viewer"))
        {
            Console.WriteLine("Usage: RemoteDesktop.Transport host   [--port 9000] [--fps 15] [--seconds 0]");
            Console.WriteLine("       RemoteDesktop.Transport viewer [--port 9000] [--address 127.0.0.1]");
            return 2;
        }

        int port = Arg(args, "--port", 9000);
        ApplicationConfiguration.Initialize();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            if (args[0] == "host")
                return new HostApp(port, Arg(args, "--fps", 15), Arg(args, "--seconds", 0)).RunAsync(cts.Token).GetAwaiter().GetResult();
            return ViewerApp.Run(Arg(args, "--address", "127.0.0.1"), port, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    static int Arg(string[] args, string name, int fallback)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var v) ? v : fallback;
    }

    static string Arg(string[] args, string name, string fallback)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }
}