#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sill.App.Cli;
using Sill.App.Ipc;
using Sill.Contracts;
using Xunit;

namespace Sill.App.Tests;

public sealed class CliAndIpcTests
{
    [Theory]
    [InlineData("--toggle", AppCommandKind.ToggleVisible)]
    [InlineData("--next", AppCommandKind.Next)]
    [InlineData("--prev", AppCommandKind.Previous)]
    [InlineData("--play-pause", AppCommandKind.PlayPause)]
    [InlineData("--refresh", AppCommandKind.RefreshLyrics)]
    [InlineData("--settings", AppCommandKind.OpenSettings)]
    [InlineData("--search", AppCommandKind.OpenLyricSearch)]
    [InlineData("--import-lyricify", AppCommandKind.ImportLyricifyBaseline)]
    [InlineData("--quit", AppCommandKind.Quit)]
    [InlineData("--offset-minus-100", AppCommandKind.OffsetMinus100)]
    [InlineData("--offset-plus-100", AppCommandKind.OffsetPlus100)]
    [InlineData("--offset-minus-500", AppCommandKind.OffsetMinus500)]
    [InlineData("--offset-plus-500", AppCommandKind.OffsetPlus500)]
    [InlineData("--offset-reset", AppCommandKind.OffsetReset)]
    public void CliParser_MapsSupportedFlagsToExpectedAppCommands(string flag, AppCommandKind expectedKind)
    {
        CliParseResult parsed = CliCommandParser.Parse(new[] { flag });
        Assert.Equal(CliExecutionMode.SendCommand, parsed.Mode);
        Assert.NotNull(parsed.Command);
        Assert.Equal(expectedKind, parsed.Command!.Kind);
    }

    [Fact]
    public void CliParser_HandlesHeadlessSmokeSeekAndInvalidArgs()
    {
        CliParseResult empty = CliCommandParser.Parse(Array.Empty<string>());
        Assert.Equal(CliExecutionMode.RunApp, empty.Mode);

        CliParseResult smoke = CliCommandParser.Parse(new[] { "--headless-smoke" });
        Assert.Equal(CliExecutionMode.HeadlessSmoke, smoke.Mode);

        CliParseResult seek = CliCommandParser.Parse(new[] { "--seek", "98500" });
        Assert.Equal(CliExecutionMode.SendCommand, seek.Mode);
        Assert.Equal(AppCommandKind.Seek, seek.Command?.Kind);
        Assert.Equal(98500L, seek.Command?.ArgumentMs);

        CliParseResult help = CliCommandParser.Parse(new[] { "--help" });
        Assert.Equal(CliExecutionMode.PrintHelp, help.Mode);

        CliParseResult bad = CliCommandParser.Parse(new[] { "--unknown-flag" });
        Assert.Equal(CliExecutionMode.InvalidArguments, bad.Mode);
    }

    [Fact]
    public async Task PipeCommandProtocol_RoundTripsEveryAppCommandAndRejectsMalformedPayloads()
    {
        foreach (AppCommandKind kind in Enum.GetValues<AppCommandKind>())
        {
            long? arg = kind == AppCommandKind.Seek ? 42_123L : null;
            var original = new AppCommand(kind, arg);
            byte[] frame = PipeCommandProtocol.SerializeToFrame(original);

            Assert.True(PipeCommandProtocol.TryDeserializeFrame(frame, out AppCommand? roundTripped));
            Assert.Equal(original, roundTripped);

            using var ms = new MemoryStream(frame);
            AppCommand? fromStream = await PipeCommandProtocol.ReadBoundedFrameAsync(ms, CancellationToken.None);
            Assert.Equal(original, fromStream);
        }

        // Reject oversized frame (> 4096 bytes)
        byte[] oversized = Encoding.UTF8.GetBytes(new string('A', PipeCommandProtocol.MaxPayloadBytes + 128));
        Assert.False(PipeCommandProtocol.TryDeserializeFrame(oversized, out _));
        using (var bigStream = new MemoryStream(oversized))
        {
            Assert.Null(await PipeCommandProtocol.ReadBoundedFrameAsync(bigStream, CancellationToken.None));
        }

        // Reject invalid JSON & wrong version
        Assert.False(PipeCommandProtocol.TryDeserializeFrame("{\"version\":99,\"kind\":\"Quit\"}\n"u8, out _));
        Assert.False(PipeCommandProtocol.TryDeserializeFrame("not-json\n"u8, out _));
    }

    [Fact]
    public async Task SingleInstanceIpcService_EnforcesMutexAndDeliversCommandsOverNamedPipe()
    {
        string uniqueId = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\Sill.Tests.Mutex.{uniqueId}";
        string pipeName = $"Sill.Tests.Pipe.{uniqueId}";

        var received = new List<AppCommand>();
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var primary = new SingleInstanceIpcService(mutexName, pipeName);
        Assert.True(primary.TryAcquirePrimaryInstance());
        Assert.True(primary.IsPrimaryInstance);

        primary.CommandReceived += cmd =>
        {
            lock (received)
            {
                received.Add(cmd);
                if (received.Count == 3)
                {
                    allArrived.TrySetResult();
                }
            }
        };
        primary.StartPipeServer();

        using var secondary = new SingleInstanceIpcService(mutexName, pipeName);
        Assert.False(secondary.TryAcquirePrimaryInstance());
        Assert.False(secondary.IsPrimaryInstance);

        Assert.True(await secondary.TrySendCommandAsync(new AppCommand(AppCommandKind.ToggleVisible)));
        Assert.True(await secondary.TrySendCommandAsync(new AppCommand(AppCommandKind.Seek, 33000)));
        Assert.True(await secondary.TrySendCommandAsync(new AppCommand(AppCommandKind.Quit)));

        await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, received.Count);
        Assert.Contains(new AppCommand(AppCommandKind.ToggleVisible), received);
        Assert.Contains(new AppCommand(AppCommandKind.Seek, 33000), received);
        Assert.Contains(new AppCommand(AppCommandKind.Quit), received);
    }
}
