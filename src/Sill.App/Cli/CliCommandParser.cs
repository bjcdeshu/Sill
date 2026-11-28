#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using Sill.Contracts;

namespace Sill.App.Cli;

public enum CliExecutionMode
{
    RunApp = 0,
    SendCommand = 1,
    HeadlessSmoke = 2,
    PrintHelp = 3,
    InvalidArguments = 4
}

public sealed record CliParseResult(
    CliExecutionMode Mode,
    AppCommand? Command = null,
    string? DataRootOverride = null,
    string? ErrorMessage = null);

public static class CliCommandParser
{
    public static CliParseResult Parse(IReadOnlyList<string> args)
    {
        if (args is null || args.Count == 0)
        {
            return new CliParseResult(CliExecutionMode.RunApp);
        }

        AppCommand? command = null;
        string? dataRoot = null;
        bool headlessSmoke = false;

        for (int i = 0; i < args.Count; i++)
        {
            string raw = args[i]?.Trim() ?? string.Empty;
            if (raw.Length == 0)
            {
                continue;
            }

            string normalized = raw.ToLowerInvariant();
            switch (normalized)
            {
                case "--help":
                case "-h":
                case "/?":
                    return new CliParseResult(CliExecutionMode.PrintHelp);

                case "--headless-smoke":
                    headlessSmoke = true;
                    break;

                case "--data-root":
                    if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        return new CliParseResult(CliExecutionMode.InvalidArguments, ErrorMessage: "Missing path after --data-root.");
                    }
                    dataRoot = args[++i];
                    break;

                case "--toggle":
                    command = new AppCommand(AppCommandKind.ToggleVisible);
                    break;

                case "--lock":
                case "--toggle-lock":
                    command = new AppCommand(AppCommandKind.ToggleInteractiveLock);
                    break;

                case "--next":
                    command = new AppCommand(AppCommandKind.Next);
                    break;

                case "--prev":
                case "--previous":
                    command = new AppCommand(AppCommandKind.Previous);
                    break;

                case "--play-pause":
                case "--playpause":
                    command = new AppCommand(AppCommandKind.PlayPause);
                    break;

                case "--refresh":
                    command = new AppCommand(AppCommandKind.RefreshLyrics);
                    break;

                case "--settings":
                    command = new AppCommand(AppCommandKind.OpenSettings);
                    break;

                case "--search":
                case "--lyric-search":
                    command = new AppCommand(AppCommandKind.OpenLyricSearch);
                    break;

                case "--import-lyricify":
                    command = new AppCommand(AppCommandKind.ImportLyricifyBaseline);
                    break;

                case "--quit":
                case "--exit":
                    command = new AppCommand(AppCommandKind.Quit);
                    break;

                case "--offset-minus-100":
                    command = new AppCommand(AppCommandKind.OffsetMinus100);
                    break;

                case "--offset-plus-100":
                    command = new AppCommand(AppCommandKind.OffsetPlus100);
                    break;

                case "--offset-minus-500":
                    command = new AppCommand(AppCommandKind.OffsetMinus500);
                    break;

                case "--offset-plus-500":
                    command = new AppCommand(AppCommandKind.OffsetPlus500);
                    break;

                case "--offset-reset":
                    command = new AppCommand(AppCommandKind.OffsetReset);
                    break;

                case "--seek":
                    if (i + 1 >= args.Count || !long.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long seekMs) || seekMs < 0)
                    {
                        return new CliParseResult(CliExecutionMode.InvalidArguments, ErrorMessage: "Expected non-negative milliseconds after --seek.");
                    }
                    i++;
                    command = new AppCommand(AppCommandKind.Seek, seekMs);
                    break;

                default:
                    return new CliParseResult(CliExecutionMode.InvalidArguments, ErrorMessage: $"Unknown argument: {raw}");
            }
        }

        if (headlessSmoke)
        {
            return new CliParseResult(CliExecutionMode.HeadlessSmoke, DataRootOverride: dataRoot);
        }

        if (command is not null)
        {
            return new CliParseResult(CliExecutionMode.SendCommand, Command: command, DataRootOverride: dataRoot);
        }

        return new CliParseResult(CliExecutionMode.RunApp, DataRootOverride: dataRoot);
    }

    public static string BuildUsageText() =>
        """
        Sill — Windows 11 240Hz Tri-Mode See-Through Liquid Glass Lyric Island

        Usage:
          Sill.exe [options]

        Options:
          --toggle            Toggle lyric island visibility
          --play-pause        Play or pause active media session
          --next              Skip to next track
          --prev              Return to previous track
          --refresh           Force re-match lyrics (bypass cache)
          --settings          Open Sill Settings Studio
          --search            Open manual lyric search & binding view
          --import-lyricify   Import Lyricify Fusion habits/cache (read-only)
          --quit              Gracefully exit running Sill instance
          --headless-smoke    Run non-intrusive optical, click-through & SMTC verification
          --help              Show this help text
        """;
}
