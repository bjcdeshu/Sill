#nullable enable
using System;
using Sill.App.Cli;
using Sill.App.Smoke;
using Sill.Contracts;
using Sill.Core.Lyrics;
using Sill.Core.Media;
using Sill.Overlay;

namespace Sill.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch
        {
        }

        CliParseResult parsed = CliCommandParser.Parse(args);

        switch (parsed.Mode)
        {
            case CliExecutionMode.PrintHelp:
                Console.WriteLine(CliCommandParser.BuildUsageText());
                return 0;

            case CliExecutionMode.InvalidArguments:
                Console.Error.WriteLine(parsed.ErrorMessage ?? "Invalid CLI arguments.");
                Console.Error.WriteLine(CliCommandParser.BuildUsageText());
                return 64;

            case CliExecutionMode.HeadlessSmoke:
                return HeadlessSmokeRunner.Run(new MediaModule());

            case CliExecutionMode.SendCommand:
                return SillApplicationHost.ForwardCliCommand(parsed.Command!);

            case CliExecutionMode.RunApp:
            default:
                IMediaModule mediaModule = new MediaModule();
                ILyricsModule lyricsModule = new LyricsModule();
                IOverlayModule overlayModule = new OverlayModule();
                return SillApplicationHost.Run(mediaModule, lyricsModule, overlayModule, parsed.DataRootOverride);
        }
    }
}
