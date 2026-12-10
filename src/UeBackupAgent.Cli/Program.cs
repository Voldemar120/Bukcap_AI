using UeBackupAgent.Core;
using UeBackupAgent.Core.Cli;

namespace UeBackupAgent.Cli;

/// <summary>
/// Console-first host for the CLI mode. All logic lives in <see cref="CliApplication"/>; the tray
/// application exposes the same commands through <c>UeBackupAgent.exe backup ...</c>.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var application = CliApplication.CreateDefault();
        return application
            .RunAsync(args, Console.Out, Console.Error)
            .GetAwaiter()
            .GetResult();
    }
}
