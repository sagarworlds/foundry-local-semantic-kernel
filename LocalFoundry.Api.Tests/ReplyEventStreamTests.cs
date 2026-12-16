using System.Text;
using LocalFoundry.Api.Endpoints;
using LocalFoundry.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LocalFoundry.Api.Tests;

public sealed class ReplyEventStreamTests
{
    [Fact]
    public async Task WriteAsync_ClientDisconnectsMidWrite_ReturnsNullWithoutThrowingOrLoggingError()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new FailingWriteStream(failOnWriteNumber: 2, new IOException("Connection reset by peer"));
        var logger = new RecordingLogger();

        var reply = await ReplyEventStream.WriteAsync(TwoTokens(), context.Response, logger, CancellationToken.None);

        Assert.Null(reply);
        Assert.DoesNotContain(LogLevel.Error, logger.Levels);
    }

    [Fact]
    public async Task WriteAsync_ClientDisconnectsOnDoneEvent_ReturnsNullWithoutThrowing()
    {
        var context = new DefaultHttpContext();
        // Write 1 = token, Write 2 = done.
        context.Response.Body = new FailingWriteStream(failOnWriteNumber: 2, new ObjectDisposedException("ResponseStream"));
        var logger = new RecordingLogger();

        var reply = await ReplyEventStream.WriteAsync(OneToken(), context.Response, logger, CancellationToken.None);

        Assert.Null(reply);
        Assert.DoesNotContain(LogLevel.Error, logger.Levels);
    }

    [Fact]
    public async Task WriteAsync_UpstreamFailsAfterFirstTokenAndClientAlsoDisconnected_LogsUpstreamErrorAndReturnsNull()
    {
        var context = new DefaultHttpContext();
        // Write 1 = first token succeeds; Write 2 = error event fails because the socket is gone.
        context.Response.Body = new FailingWriteStream(failOnWriteNumber: 2, new IOException("Broken pipe"));
        var logger = new RecordingLogger();

        var reply = await ReplyEventStream.WriteAsync(
            TokenThenError(new HttpRequestException("Upstream reset")), context.Response, logger, CancellationToken.None);

        Assert.Null(reply);
        Assert.Contains(LogLevel.Error, logger.Levels);
    }

    [Fact]
    public async Task WriteAsync_UpstreamFailsAfterFirstToken_WritesInBandErrorEventAndReturnsNull()
    {
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;
        var logger = new RecordingLogger();

        var reply = await ReplyEventStream.WriteAsync(
            TokenThenError(new HttpRequestException("Upstream reset")), context.Response, logger, CancellationToken.None);

        Assert.Null(reply);
        var events = SseEvent.Parse(Encoding.UTF8.GetString(body.ToArray()));
        Assert.Equal(["token", "error"], events.Select(e => e.Name));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, events[1].Read<ChatStreamError>().Status);
    }

    [Fact]
    public async Task WriteAsync_ClientCancelsWhileWaitingForNextToken_ReturnsNullWithoutLoggingError()
    {
        using var cts = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var logger = new RecordingLogger();

        var reply = await ReplyEventStream.WriteAsync(
            TokenThenCancel(cts), context.Response, logger, cts.Token);

        Assert.Null(reply);
        Assert.DoesNotContain(LogLevel.Error, logger.Levels);
    }

    private static async IAsyncEnumerable<string> OneToken()
    {
        yield return "Hello";
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<string> TwoTokens()
    {
        yield return "Hello";
        await Task.Yield();
        yield return " world";
    }

    private static async IAsyncEnumerable<string> TokenThenError(Exception error)
    {
        yield return "Hello";
        await Task.Yield();
        throw error;
    }

    private static async IAsyncEnumerable<string> TokenThenCancel(CancellationTokenSource cts)
    {
        yield return "Hello";
        cts.Cancel();
        await Task.Delay(TimeSpan.FromSeconds(10), cts.Token);
    }

    private sealed class FailingWriteStream(int failOnWriteNumber, Exception exceptionToThrow) : Stream
    {
        private int _writes;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ++_writes >= failOnWriteNumber
                ? ValueTask.FromException(exceptionToThrow)
                : ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Levels.Add(logLevel);
    }
}
