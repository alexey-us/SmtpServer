using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SmtpServer.Protocol;
using SmtpServer.Text;

namespace SmtpServer.IO
{
    internal static class PipeReaderExtensions
    {
        // ReSharper disable once InconsistentNaming
        static readonly byte[] CRLF = { 13, 10 };
        static readonly byte[] DotBlock = { 13, 10, 46, 13, 10 };
        static readonly byte[] DotBlockStuffing = { 13, 10, 46, 46 };
        const int DataChunkSize = 16 * 1024;

        /// <summary>
        /// Read from the reader until the sequence is found.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="sequence">The sequence to find to terminate the read operation.</param>
        /// <param name="func">The callback to execute to process the buffer.</param>
        /// <param name="maxMessageSizeOptions">Handling of MaxMessageSize.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The value that was read from the buffer.</returns>
        static async ValueTask ReadUntilAsync(PipeReader reader, byte[] sequence, Func<ReadOnlySequence<byte>, Task> func, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }
            
            var read = await reader.ReadAsync(cancellationToken);
            var head = read.Buffer.Start;

            while (read.IsCanceled == false && read.IsCompleted == false && read.Buffer.IsEmpty == false)
            {
                if (maxMessageSizeOptions.Handling == MaxMessageSizeHandling.Strict && read.Buffer.Length > maxMessageSizeOptions.Length)
                {
                    throw new SmtpResponseException(SmtpResponse.MaxMessageSizeExceeded, true);
                }

                if (read.Buffer.TryFind(sequence, ref head, out var tail))
                {
                    try
                    {
                        await func(read.Buffer.Slice(read.Buffer.Start, head));
                    }
                    finally
                    {
                        reader.AdvanceTo(tail);
                    }

                    return;
                }

                reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);
                
                read = await reader.ReadAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Read from the reader until the sequence is found.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="sequence">The sequence to find to terminate the read operation.</param>
        /// <param name="func">The callback to execute to process the buffer.</param>
        /// <param name="maxLength">The maximum length to read before the terminator.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The value that was read from the buffer.</returns>
        static async ValueTask ReadUntilAsync(PipeReader reader, byte[] sequence, Func<ReadOnlySequence<byte>, Task> func, int maxLength, CancellationToken cancellationToken)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            var read = await reader.ReadAsync(cancellationToken);
            var head = read.Buffer.Start;

            while (read.IsCanceled == false && read.IsCompleted == false && read.Buffer.IsEmpty == false)
            {
                if (read.Buffer.TryFind(sequence, ref head, out var tail))
                {
                    var line = read.Buffer.Slice(read.Buffer.Start, head);
                    if (line.Length > maxLength)
                    {
                        throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.SyntaxError, "command line length exceeds maximum command line length"), true);
                    }

                    try
                    {
                        await func(line);
                    }
                    finally
                    {
                        reader.AdvanceTo(tail);
                    }

                    return;
                }

                if (read.Buffer.Length > maxLength)
                {
                    throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.SyntaxError, "command line length exceeds maximum command line length"), true);
                }

                reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);

                read = await reader.ReadAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="func">The action to process the buffer.</param>
        /// <param name="maxMessageSizeOptions">Handling of MaxMessageSize.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static ValueTask ReadLineAsync(this PipeReader reader, Func<ReadOnlySequence<byte>, Task> func, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            return ReadUntilAsync(reader, CRLF, func, maxMessageSizeOptions, cancellationToken);
        }

        /// <summary>
        /// Reads a command line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="func">The action to process the buffer.</param>
        /// <param name="maxLineLength">The maximum line length in bytes, excluding the terminating CRLF.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static ValueTask ReadLineAsync(this PipeReader reader, Func<ReadOnlySequence<byte>, Task> func, int maxLineLength, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            return ReadUntilAsync(reader, CRLF, func, maxLineLength, cancellationToken);
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="maxMessageSizeOptions">Handling of MaxMessageSize.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static ValueTask<string> ReadLineAsync(this PipeReader reader, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            return reader.ReadLineAsync(Encoding.ASCII, maxMessageSizeOptions, cancellationToken);
        }

        /// <summary>
        /// Reads a command line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="maxLineLength">The maximum line length in bytes, excluding the terminating CRLF.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static ValueTask<string> ReadLineAsync(this PipeReader reader, int maxLineLength, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            return reader.ReadLineAsync(Encoding.ASCII, maxLineLength, cancellationToken);
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="encoding">The encoding to use when converting the input.</param>
        /// <param name="maxMessageSizeOptions"> Handling of MaxMessageSize</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static async ValueTask<string> ReadLineAsync(this PipeReader reader, Encoding encoding, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            var text = string.Empty;

            await reader.ReadLineAsync(
                buffer =>
                {
                    text = StringUtil.Create(buffer, encoding);

                    return Task.CompletedTask;
                },
                maxMessageSizeOptions,
                cancellationToken);

            return text;
        }

        /// <summary>
        /// Reads a command line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="encoding">The encoding to use when converting the input.</param>
        /// <param name="maxLineLength">The maximum line length in bytes, excluding the terminating CRLF.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static async ValueTask<string> ReadLineAsync(this PipeReader reader, Encoding encoding, int maxLineLength, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            var text = string.Empty;

            await reader.ReadLineAsync(
                buffer =>
                {
                    text = StringUtil.Create(buffer, encoding);

                    return Task.CompletedTask;
                },
                maxLineLength,
                cancellationToken);

            return text;
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="func">The action to process the buffer.</param>
        /// <param name="maxMessageSizeOptions">Handling of MaxMessageSize.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The value that was read from the buffer.</returns>
        internal static async ValueTask ReadDotBlockAsync(this PipeReader reader, Func<ReadOnlySequence<byte>, Task> func, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken = default)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            await ReadUntilAsync(
                reader,
                DotBlock,
                buffer =>
                {
                    buffer = Unstuff(buffer);

                    return func(buffer);
                },
                maxMessageSizeOptions,
                cancellationToken);

            static ReadOnlySequence<byte> Unstuff(ReadOnlySequence<byte> buffer)
            {
                var head = buffer.GetPosition(0);
                var start = head;
                
                var segments = new ByteArraySegmentList();
                
                while (buffer.TryFind(DotBlockStuffing, ref head, out var tail))
                {
                    var slice = buffer.Slice(start, buffer.GetPosition(3, head));

                    segments.Append(ref slice);

                    start = tail;
                    head = tail;
                }

                var remaining = buffer.Slice(start);
                segments.Append(ref remaining);
                
                return segments.Build();
            }
        }

        /// <summary>
        /// Reads a dot block from the reader and writes the unstuffed content to the writer.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="writer">The writer to stream the message content to.</param>
        /// <param name="maxMessageSizeOptions">Handling of MaxMessageSize.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="onTerminated">Notifies the caller before the writer signals clean EOF.</param>
        /// <returns>The value that was read from the buffer.</returns>
        internal static async ValueTask ReadDotBlockAsync(this PipeReader reader, PipeWriter writer, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken = default, Action onTerminated = null)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }

            Exception error = null;

            try
            {
                await CopyDotBlockAsync(reader, writer, maxMessageSizeOptions, cancellationToken).ConfigureAwait(false);
                onTerminated?.Invoke();
            }
            catch (Exception exception)
            {
                error = exception;
                throw;
            }
            finally
            {
                writer.Complete(error);
            }
        }

        static async ValueTask CopyDotBlockAsync(PipeReader reader, PipeWriter writer, IMaxMessageSizeOptions maxMessageSizeOptions, CancellationToken cancellationToken)
        {
            long consumedLength = 0;
            var atStart = true;

            while (true)
            {
                var read = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var buffer = read.Buffer;

                // On failure DATA cannot be resumed as SMTP commands. Release this read even
                // when parsing, flushing, or an explicit CancelPendingRead fails.
                var consumed = buffer.End;
                var examined = buffer.End;
                try
                {
                    if (read.IsCanceled)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    cancellationToken.ThrowIfCancellationRequested();

                    var (end, bodyLength, terminated, needsMore) = CopyDataChunk(buffer, writer, atStart);
                    consumedLength += bodyLength;
                    EnsureMessageSize(maxMessageSizeOptions, consumedLength);

                    if (needsMore && read.IsCompleted)
                    {
                        throw new EndOfStreamException("SMTP DATA ended before its terminator.");
                    }

                    if (bodyLength > 0)
                    {
                        var flush = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                        if (flush.IsCanceled || flush.IsCompleted)
                        {
                            throw new OperationCanceledException("The SMTP DATA stream was interrupted.", cancellationToken);
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    consumed = end;
                    examined = needsMore ? buffer.End : end;
                    if (terminated)
                    {
                        return;
                    }
                    atStart &= bodyLength == 0;
                }
                finally
                {
                    reader.AdvanceTo(consumed, examined);
                }
            }
        }

        static void EnsureMessageSize(IMaxMessageSizeOptions maxMessageSizeOptions, long length)
        {
            if (maxMessageSizeOptions.Handling == MaxMessageSizeHandling.Strict && length > maxMessageSizeOptions.Length)
            {
                throw new SmtpResponseException(SmtpResponse.MaxMessageSizeExceeded, true);
            }
        }

        static (SequencePosition End, long BodyLength, bool Terminated, bool NeedsMore) CopyDataChunk(ReadOnlySequence<byte> buffer, PipeWriter writer, bool atStart)
        {
            var scan = new SequenceReader<byte>(buffer);
            var start = buffer.Start;
            while (scan.Consumed < DataChunkSize && scan.TryPeek(out var value))
            {
                var probe = scan;
                if (value == 13)
                {
                    probe.Advance(1);
                    if (!probe.TryRead(out var lf))
                    {
                        break;
                    }
                    if (lf != 10)
                    {
                        scan.Advance(1);
                        atStart = false;
                        continue;
                    }
                }
                else if (!(atStart && value == 46))
                {
                    scan.Advance(1);
                    atStart = false;
                    continue;
                }

                // Look past CRLF (or the start of the block) before committing any
                // bytes of a potential terminator. The unresolved suffix is at most four bytes.
                var dot = probe.Position;
                if (!probe.TryRead(out var next))
                {
                    break;
                }
                if (next != 46)
                {
                    scan.Advance(2);
                    atStart = false;
                    continue;
                }

                var afterDot = probe;
                if (!probe.TryRead(out var after))
                {
                    break;
                }
                if (after == 13)
                {
                    if (!probe.TryRead(out var lf))
                    {
                        break;
                    }
                    if (lf == 10)
                    {
                        // Preserve the DATA store contract: omit the CRLF immediately
                        // preceding the terminating dot, as well as the dot line itself.
                        Write(writer, buffer.Slice(start, scan.Position));
                        return (probe.Position, scan.Consumed, true, false);
                    }
                }

                Write(writer, buffer.Slice(start, dot));
                start = afterDot.Position;
                scan = afterDot;
                atStart = false;
            }

            Write(writer, buffer.Slice(start, scan.Position));
            return (scan.Position, scan.Consumed, false, scan.Consumed < DataChunkSize);
        }

        static void Write(PipeWriter writer, ReadOnlySequence<byte> buffer)
        {
            var position = buffer.GetPosition(0);

            while (buffer.TryGet(ref position, out var memory))
            {
                if (memory.Length == 0)
                {
                    continue;
                }

                var span = writer.GetSpan(memory.Length);
                memory.Span.CopyTo(span);
                writer.Advance(memory.Length);
            }
        }
    }
}
