using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SmtpServer.ComponentModel;
using SmtpServer.IO;
using SmtpServer.Mail;
using SmtpServer.Protocol;
using SmtpServer.Storage;
using Xunit;

namespace SmtpServer.Tests
{
    public sealed class StreamingDataProtocolTests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task DotStuffingAndTerminatorSurviveFragmentedInput(int readSize)
        {
            var input = PipeReader.Create(new FragmentedStream("..first\r\n...second\r\n\r\n..third\r\n.\r\nNOOP\r\n", readSize));
            var output = new Pipe();

            await input.ReadDotBlockAsync(output.Writer, new MaxMessageSizeOptions());
            Assert.Equal(".first\r\n..second\r\n\r\n.third", await ReadAllAsync(output.Reader));
            Assert.Equal("NOOP", await input.ReadLineAsync(100));
            await input.CompleteAsync();
        }

        [Fact]
        public async Task EmptyDataTerminatorIsAcceptedOnCompletedInput()
        {
            var input = new Pipe();
            var output = new Pipe();
            await input.Writer.WriteAsync(Encoding.ASCII.GetBytes(".\r\nNOOP\r\n"));
            await input.Writer.CompleteAsync();

            await input.Reader.ReadDotBlockAsync(output.Writer, new MaxMessageSizeOptions());
            Assert.Equal(string.Empty, await ReadAllAsync(output.Reader));
            var remaining = await input.Reader.ReadAsync();
            Assert.Equal("NOOP\r\n", Encoding.ASCII.GetString(remaining.Buffer.ToArray()));
            input.Reader.AdvanceTo(remaining.Buffer.End);
            await input.Reader.CompleteAsync();
        }

        [Theory]
        [InlineData("")]
        [InlineData("partial body")]
        [InlineData("partial body\r\n.\r")]
        public async Task PrematureEofFaultsBothProducerAndConsumer(string text)
        {
            var input = PipeReader.Create(new FragmentedStream(text, 2));
            var output = new Pipe();

            await Assert.ThrowsAsync<EndOfStreamException>(() => input.ReadDotBlockAsync(output.Writer, new MaxMessageSizeOptions()).AsTask());
            await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAllAsync(output.Reader));
            await input.CompleteAsync();
        }

        [Fact]
        public async Task CancelPendingReadFaultsOutput()
        {
            var input = new Pipe();
            var output = new Pipe();
            var producer = input.Reader.ReadDotBlockAsync(output.Writer, new MaxMessageSizeOptions()).AsTask();
            input.Reader.CancelPendingRead();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => producer.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAllAsync(output.Reader));
            await input.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }

        [Fact]
        public async Task LargeBufferedInputStopsAtBoundedBackpressure()
        {
            var input = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
            var output = new Pipe(new PipeOptions(pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 32 * 1024));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var body = new string('x', 1024 * 1024 - 1) + "\r\n..line";
            await input.Writer.WriteAsync(Encoding.ASCII.GetBytes(body + "\r\n.\r\n"), timeout.Token);
            await input.Writer.CompleteAsync();

            var producer = input.Reader.ReadDotBlockAsync(output.Writer, new MaxMessageSizeOptions(), timeout.Token).AsTask();
            Assert.False(producer.IsCompleted);
            var first = await output.Reader.ReadAsync(timeout.Token);
            Assert.InRange(first.Buffer.Length, 1L, 80L * 1024);
            output.Reader.AdvanceTo(first.Buffer.Start);

            Assert.Equal(body.Remove(body.Length - 6, 1), await ReadAllAsync(output.Reader, timeout.Token));
            await producer.WaitAsync(timeout.Token);
            await input.Reader.CompleteAsync();
        }

        [Theory]
        [InlineData(SmtpReplyCode.InsufficientStorage, "452")]
        [InlineData(SmtpReplyCode.Ok, "554")]
        public async Task EarlyStoreReturnUnblocksPausedWriterAndClosesSession(SmtpReplyCode storeReply, string expectedReply)
        {
            var input = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
            var output = new Pipe();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await input.Writer.WriteAsync(new byte[1024 * 1024], timeout.Token);
            var store = new DelegatingStore(async (reader, token) =>
            {
                // Examine the paused writer's data without consuming it. The producer
                // cannot leave FlushAsync until the command cancels it.
                var read = await reader.ReadAsync(token);
                Assert.True(read.Buffer.Length >= 64 * 1024);
                reader.AdvanceTo(read.Buffer.Start);
                return new SmtpResponse(storeReply);
            });
            var context = CreateContext(input, output, store);

            await new DataCommand().ExecuteAsync(context, timeout.Token).WaitAsync(timeout.Token);
            Assert.False(timeout.IsCancellationRequested);
            Assert.True(context.IsQuitRequested);
            Assert.StartsWith("354 ", await output.Reader.ReadLineAsync(100, timeout.Token));
            Assert.StartsWith(expectedReply, await output.Reader.ReadLineAsync(100, timeout.Token));

            await input.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
            await output.Writer.CompleteAsync();
        }

        [Fact]
        public async Task CommandDoesNotAcknowledgeTruncatedData()
        {
            var input = new Pipe();
            var output = new Pipe();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await input.Writer.WriteAsync(Encoding.ASCII.GetBytes("partial\r\n.\r"), timeout.Token);
            await input.Writer.CompleteAsync();
            var sawEofFailure = false;
            var store = new DelegatingStore(async (reader, token) =>
            {
                await Assert.ThrowsAsync<EndOfStreamException>(() => reader.CopyToAsync(Stream.Null, token));
                sawEofFailure = true;
                return SmtpResponse.Ok;
            });
            var context = CreateContext(input, output, store);

            Assert.False(await new DataCommand().ExecuteAsync(context, timeout.Token).WaitAsync(timeout.Token));
            Assert.True(sawEofFailure);
            Assert.True(context.IsQuitRequested);
            Assert.StartsWith("354 ", await output.Reader.ReadLineAsync(100, timeout.Token));
            Assert.StartsWith("554 ", await output.Reader.ReadLineAsync(100, timeout.Token));

            await input.Reader.CompleteAsync();
            await output.Reader.CompleteAsync();
            await output.Writer.CompleteAsync();
        }

        static SmtpSessionContext CreateContext(Pipe input, Pipe output, IMessageStore store)
        {
            var endpoint = new EndpointDefinitionBuilder().Build();
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint)
                .Extensions(extensions => extensions.Chunking(false)).Build();
            var services = new ServiceProvider();
            services.Add(store);
            var context = new SmtpSessionContext(services, options, endpoint) { Pipe = new TestDuplexPipe(input.Reader, output.Writer) };
            context.Transaction.To.Add(new Mailbox("recipient@example.com"));
            return context;
        }

        sealed class DelegatingStore(Func<PipeReader, CancellationToken, Task<SmtpResponse>> save) : MessageStore, IStreamingMessageStore
        {
            public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, PipeReader reader, CancellationToken cancellationToken) =>
                save(reader, cancellationToken);
        }

        sealed class TestDuplexPipe(PipeReader input, PipeWriter output) : ISecurableDuplexPipe
        {
            public PipeReader Input => input;
            public PipeWriter Output => output;
            public bool IsSecure => false;
            public SslProtocols SslProtocol => SslProtocols.None;
            public Task UpgradeAsync(X509Certificate certificate, SslProtocols protocols, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public void Dispose() { }
        }

        static async Task<string> ReadAllAsync(PipeReader reader, CancellationToken token = default)
        {
            try
            {
                using var stream = new MemoryStream();
                await reader.CopyToAsync(stream, token);
                return Encoding.ASCII.GetString(stream.ToArray());
            }
            finally
            {
                await reader.CompleteAsync();
            }
        }

        sealed class FragmentedStream : MemoryStream
        {
            readonly int _readSize;

            public FragmentedStream(string content, int readSize) : base(Encoding.ASCII.GetBytes(content)) => _readSize = readSize;

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                base.ReadAsync(buffer.Slice(0, Math.Min(_readSize, buffer.Length)), cancellationToken);
        }
    }
}
