using RemoteDesktop.Spike.UI;

namespace RemoteDesktop.Spike;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var form = new MainForm();
        if (args.Contains("--auto"))
        {
            var options = AutoRun.Options.Parse(args);
            int exitCode = 2;
            form.Shown += async (_, _) =>
            {
                try { exitCode = await AutoRun.RunAsync(form, options); }
                catch (Exception ex) { Console.Error.WriteLine(ex); exitCode = 3; }
                finally { form.Close(); }
            };
            Application.Run(form);
            return exitCode;
        }

        Application.Run(form);
        return 0;
    }
}
