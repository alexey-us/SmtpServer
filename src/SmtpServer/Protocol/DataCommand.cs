using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using SmtpServer.ComponentModel;
using SmtpServer.IO;
using SmtpServer.Storage;

namespace SmtpServer.Protocol
{
    /// <summary>
    /// Data Command
    /// </summary>
    public sealed class DataCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Data Command
        /// </summary>
        public const string Command = "DATA";

        /// <summary>
        /// Constructor.
        /// </summary>
        public DataCommand() : base(Command) { }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Returns true if the command executed successfully such that the transition to the next state should occurr, false 
        /// if the current state is to be maintained.</returns>
        internal override async Task<bool> ExecuteAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            if (context.Transaction.To.Count == 0)
            {
                await context.Pipe.Output.WriteReplyAsync(SmtpResponse.NoValidRecipientsGiven, cancellationToken).ConfigureAwait(false);
                return false;
            }

            await context.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.StartMailInput, "end with <CRLF>.<CRLF>"), cancellationToken).ConfigureAwait(false);

            var messageStore = context.ServiceProvider.GetService<IMessageStoreFactory, IMessageStore>(context, MessageStore.Default);

            try
            {
                using var container = new DisposableContainer<IMessageStore>(messageStore);

                var response = container.Instance is IStreamingMessageStore streamingMessageStore
                    ? await SaveAsync(streamingMessageStore, context, cancellationToken).ConfigureAwait(false)
                    : await SaveAsync(container.Instance, context, cancellationToken).ConfigureAwait(false);
                    
                await context.Pipe.Output.WriteReplyAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (SmtpResponseException)
            {
                // Let the session handler send the protocol response and honor IsQuitRequested.
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                await context.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.TransactionFailed), cancellationToken).ConfigureAwait(false);
                return false;
            }

            return true;
        }

        static async Task<SmtpResponse> SaveAsync(IMessageStore messageStore, SmtpSessionContext context, CancellationToken cancellationToken)
        {
            SmtpResponse response = null;

            await context.Pipe.Input.ReadDotBlockAsync(
                async buffer =>
                {
                    response = await messageStore.SaveAsync(context, context.Transaction, buffer, cancellationToken).ConfigureAwait(false);
                },
                context.ServerOptions.MaxMessageSizeOptions,
                cancellationToken).ConfigureAwait(false);

            return response;
        }

        static async Task<SmtpResponse> SaveAsync(IStreamingMessageStore messageStore, SmtpSessionContext context, CancellationToken cancellationToken)
        {
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 32 * 1024));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var terminated = false;
            var readTask = context.Pipe.Input.ReadDotBlockAsync(pipe.Writer, context.ServerOptions.MaxMessageSizeOptions, linked.Token,
                () => Volatile.Write(ref terminated, true)).AsTask();
            var saveTask = SaveToStoreAsync();

            try
            {
                var first = await Task.WhenAny(readTask, saveTask).ConfigureAwait(false);
                if (first == saveTask && !readTask.IsCompleted && !Volatile.Read(ref terminated))
                {
                    // The store stopped consuming. Unread DATA cannot be treated as commands.
                    context.IsQuitRequested = true;
                    linked.Cancel();
                    try
                    {
                        await readTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (linked.IsCancellationRequested)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            var response = await saveTask.ConfigureAwait(false);
                            return response != null && (int)response.ReplyCode >= 400 ? response : SmtpResponse.TransactionFailed;
                        }
                        catch (SmtpResponseException exception) when ((int)exception.Response.ReplyCode < 400)
                        {
                            return SmtpResponse.TransactionFailed;
                        }
                    }
                }

                try
                {
                    await readTask.ConfigureAwait(false);
                }
                catch
                {
                    context.IsQuitRequested = true;
                    linked.Cancel();
                    throw;
                }

                return await saveTask.ConfigureAwait(false);
            }
            finally
            {
                // Observe store failures even when a producer failure determined the reply.
                try { await saveTask.ConfigureAwait(false); }
                catch (Exception) { }
                pipe.Reader.Complete();
            }

            // Capture synchronous store exceptions as task failures as well.
            async Task<SmtpResponse> SaveToStoreAsync() =>
                await messageStore.SaveAsync(context, context.Transaction, pipe.Reader, linked.Token).ConfigureAwait(false);
        }
    }
}
