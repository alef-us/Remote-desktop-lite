namespace RemoteDesktop.Transport;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("host" or "viewer"))
        {
            Console.WriteLine("Usage: RemoteDesktop.Transport host [--bind 127.0.0.1] [--port 9477] [--fps 15] [--seconds 0]");
            Console.WriteLine("       RemoteDesktop.Transport viewer [--port 9477] [--address 127.0.0.1]");
            Console.WriteLine("WSS mode: add --server https://your-server (host reads RDL_OWNER_TOKEN; viewer prompts for invitation).");
            Console.WriteLine("Optional WSS --identity-directory PATH isolates a test identity; default is the current Windows profile.");
            Console.WriteLine("Optional WSS --relay-only requires TURN and forbids direct ICE fallback.");
            return 2;
        }

        int port = Arg(args, "--port", 9477);
        ApplicationConfiguration.Initialize();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            Uri? server = Array.IndexOf(args, "--server") < 0 ? null : InternetSignaling.ValidateServer(Arg(args, "--server", ""));
            bool relayOnly = Array.IndexOf(args, "--relay-only") >= 0;
            if (relayOnly && server is null) throw new ArgumentException("--relay-only requires WSS --server mode.");
            if (server != null && (Array.IndexOf(args, "--bind") >= 0 || Array.IndexOf(args, "--address") >= 0))
                throw new ArgumentException("Do not combine --server with direct LAN --bind/--address.");
            string? identityDirectory = Array.IndexOf(args, "--identity-directory") < 0 ? null : Arg(args, "--identity-directory", "");
            if (identityDirectory != null && (server == null || string.IsNullOrWhiteSpace(identityDirectory)))
                throw new ArgumentException("--identity-directory requires WSS mode and a nonempty path.");
            if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            if (args[0] == "host")
            {
                int fps = Arg(args, "--fps", 15), seconds = Arg(args, "--seconds", 0);
                if (fps is < 1 or > 60 || seconds < 0) throw new ArgumentException("FPS must be 1..60; seconds must be nonnegative.");
                using var host = new HostApp(System.Net.IPAddress.Parse(Arg(args, "--bind", "127.0.0.1")), port, fps, seconds, server, identityDirectory, relayOnly);
                cts.Token.Register(() => host.BeginInvoke(host.Close));
                Application.Run(host);
                return host.ExitCode;
            }
            using var viewer = new ViewerApp(Arg(args, "--address", "127.0.0.1"), port, server, identityDirectory, relayOnly);
            cts.Token.Register(() => viewer.BeginInvoke(viewer.Close));
            Application.Run(viewer);
            return viewer.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Startup failed: " + ex.Message);
            return 1;
        }
    }

    static int Arg(string[] args, string name, int fallback)
    {
        int i = Array.IndexOf(args, name);
        if (i < 0) return fallback;
        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out var value))
            throw new ArgumentException("Invalid value for " + name);
        return value;
    }

    static string Arg(string[] args, string name, string fallback)
    {
        int i = Array.IndexOf(args, name);
        if (i < 0) return fallback;
        if (i + 1 >= args.Length) throw new ArgumentException("Missing value for " + name);
        return args[i + 1];
    }
}