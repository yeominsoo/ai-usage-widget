using System;
using System.Net;
using System.Runtime.InteropServices;
using AiUsageWidget.Services;

namespace AiUsageWidget;

public static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    public static int Main(string[] args)
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

        if (args.Length > 0)
        {
            var arg = args[0];
            if (string.Equals(arg, "--statusline", StringComparison.OrdinalIgnoreCase))
            {
                return ClaudeHookService.RunStatusLineFromStdin();
            }

            if (string.Equals(arg, "--install-claude-hook", StringComparison.OrdinalIgnoreCase))
            {
                AttachConsole(-1);
                var result = ClaudeHookService.Install();
                Console.WriteLine(result.Message);
                return result.Success ? 0 : 1;
            }

            if (string.Equals(arg, "--uninstall-claude-hook", StringComparison.OrdinalIgnoreCase))
            {
                AttachConsole(-1);
                var result = ClaudeHookService.Uninstall();
                Console.WriteLine(result.Message);
                return result.Success ? 0 : 1;
            }
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
