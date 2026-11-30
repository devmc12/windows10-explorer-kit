// Collects shell selections within bounded time and memory before copying paths
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Win10ExplorerKit.Features.CopyPaths
{
    internal static class CopyPathService
    {
        // Session-local ownership key for shell item aggregation
        private const string MutexName = @"Local\Win10ExplorerKit.Aggregator";
        // Named pipe accepting paths from sibling shell invocations
        private const string PipeName = "Win10ExplorerKit.AggregatorPipe";
        // Maximum collection duration in milliseconds for per-item shell launches
        private const int CollectionWindowMilliseconds = 750;
        // Maximum aggregate payload size in bytes from sibling invocations
        private const int MaximumPayloadBytes = 1024 * 1024;
        // Maximum received Windows path length in characters
        private const int MaximumPathCharacters = 32767;

        /// <summary>
        /// Copies a shell selection, aggregating separate item invocations when needed
        /// </summary>
        /// <param name="inputPaths">Paths supplied by Explorer</param>
        /// <param name="plain">Whether to omit surrounding double quotes</param>
        /// <param name="copied">Optional notification after this process writes the clipboard</param>
        /// <returns>True if the clipboard write or forwarding succeeded</returns>
        public static bool CopyFromShell(IEnumerable<string> inputPaths, bool plain, Action copied = null)
        {
            bool wroteClipboard = false;
            bool result = CollectFromShell(inputPaths, plain, () => wroteClipboard = true);
            if (result && wroteClipboard) copied?.Invoke();
            return result;
        }

        /// <summary>Releases collection ownership before the caller performs post-copy notifications</summary>
        /// <param name="inputPaths">Shell selection</param><param name="plain">Unquoted output</param>
        /// <param name="copied">Records a successful local clipboard write</param>
        /// <returns>Whether copying or forwarding succeeded</returns>
        private static bool CollectFromShell(IEnumerable<string> inputPaths, bool plain, Action copied)
        {
            var paths = PathFormatter.NormalizeAndDeduplicate(inputPaths);
            if (paths.Count == 0)
            {
                return false;
            }

            // If the shell passed all selected items in one invocation, copy immediately
            if (paths.Count > 1)
            {
                return CompleteCopy(paths, plain, copied);
            }

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (TrySendToOwner(paths))
                    {
                        return true;
                    }

                    return CompleteCopy(paths, plain, copied);
                }

                // The owner waits briefly because Explorer can launch one process per item
                var collected = new List<string>(paths);
                var seen = new HashSet<string>(collected, StringComparer.OrdinalIgnoreCase);
                var clock = Stopwatch.StartNew();
                int byteBudget = MaximumPayloadBytes;

                while (clock.ElapsedMilliseconds < CollectionWindowMilliseconds && byteBudget > 0)
                {
                    int remaining = Math.Max(1, CollectionWindowMilliseconds - (int)clock.ElapsedMilliseconds);
                    using (var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        // BeginWaitForConnection requires an asynchronous pipe handle
                        PipeOptions.Asynchronous))
                    {
                        IAsyncResult wait = server.BeginWaitForConnection(null, null);
                        // Close timed-out handles before completing the pending async operation
                        using (WaitHandle waitHandle = wait.AsyncWaitHandle)
                        {
                            if (!waitHandle.WaitOne(remaining))
                            {
                                server.Close();
                                try
                                {
                                    server.EndWaitForConnection(wait);
                                }
                                catch (ObjectDisposedException)
                                {
                                }
                                catch (IOException)
                                {
                                }

                                break;
                            }

                            server.EndWaitForConnection(wait);
                        }

                        byteBudget -= ReceivePathsAsync(server, clock, byteBudget, collected, seen)
                            .GetAwaiter().GetResult();
                    }
                }

                bool result = CompleteCopy(collected, plain, copied);
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex is disposed below. A failed release does not change the
                    // clipboard result and can happen if the process is being torn down
                }

                return result;
            }
        }

        /// <summary>Notifies only the invocation that actually copied the aggregate</summary>
        /// <param name="paths">Accepted paths</param><param name="plain">Unquoted output</param>
        /// <param name="copied">Optional post-copy notification</param><returns>Clipboard write result</returns>
        private static bool CompleteCopy(IEnumerable<string> paths, bool plain, Action copied)
        {
            bool result = PutOnClipboard(paths, plain);
            if (result) copied?.Invoke();
            return result;
        }

        /// <summary>
        /// Receives a complete sibling payload within the shared collection deadline and byte budget
        /// </summary>
        /// <param name="server">Connected asynchronous pipe closed when its read times out</param>
        /// <param name="clock">Monotonic clock started before accepting the first connection</param>
        /// <param name="byteBudget">Remaining aggregate payload allowance in bytes</param>
        /// <param name="collected">Previously accepted paths retained on failure</param>
        /// <param name="seen">Case-insensitive set of accepted paths</param>
        /// <returns>Bytes consumed, capped at the supplied allowance</returns>
        internal static async Task<int> ReceivePathsAsync(NamedPipeServerStream server, Stopwatch clock,
            int byteBudget, IList<string> collected, ISet<string> seen)
        {
            int consumed = 0;
            int remaining = CollectionWindowMilliseconds - (int)clock.ElapsedMilliseconds;
            if (remaining <= 0) return 0;
            using (var deadlineCancellation = new CancellationTokenSource())
            using (var payload = new MemoryStream())
            {
                Task deadline = Task.Delay(remaining, deadlineCancellation.Token);
                var buffer = new byte[4096];
                try
                {
                    while (clock.ElapsedMilliseconds < CollectionWindowMilliseconds)
                    {
                        Task<int> read = server.ReadAsync(buffer, 0, Math.Min(buffer.Length, byteBudget - consumed + 1));
                        if (await Task.WhenAny(read, deadline).ConfigureAwait(false) != read)
                        {
                            server.Dispose();
                            _ = read.ContinueWith(task => { var ignored = task.Exception; },
                                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                            return consumed;
                        }

                        int count = await read.ConfigureAwait(false);
                        consumed += count;
                        if (consumed > byteBudget) return byteBudget;
                        if (count == 0)
                        {
                            payload.Position = 0;
                            using (var reader = new StreamReader(payload, Encoding.UTF8))
                            {
                                string line;
                                while ((line = reader.ReadLine()) != null)
                                {
                                    if (clock.ElapsedMilliseconds >= CollectionWindowMilliseconds) break;
                                    if (line.Length <= MaximumPathCharacters) AddPath(line, collected, seen);
                                }
                            }
                            return consumed;
                        }
                        payload.Write(buffer, 0, count);
                    }
                }
                catch (IOException)
                {
                    // Preserve paths accepted before the disconnected sibling
                }
                finally
                {
                    deadlineCancellation.Cancel();
                }
            }
            return consumed;
        }

        /// <summary>
        /// Writes deduplicated paths as Unicode lines with bounded clipboard retries
        /// </summary>
        /// <param name="inputPaths">Paths to normalize and copy</param>
        /// <param name="plain">Whether to omit surrounding double quotes</param>
        /// <returns>True if the clipboard accepted the text</returns>
        public static bool PutOnClipboard(IEnumerable<string> inputPaths, bool plain)
        {
            string text = PathFormatter.Format(inputPaths, plain);
            return text.Length > 0 && ClipboardService.SetText(text);
        }

        /// <summary>
        /// Forwards item paths to the process owning the collection window
        /// </summary>
        /// <param name="paths">Paths belonging to this shell invocation</param>
        /// <returns>True if the owner accepted the connection and payload</returns>
        private static bool TrySendToOwner(IList<string> paths)
        {
            for (int attempt = 0; attempt < 14; attempt++)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                    {
                        client.Connect(80);
                        using (var writer = new StreamWriter(client, Encoding.UTF8))
                        {
                            foreach (string path in paths)
                            {
                                writer.WriteLine(path);
                            }

                            writer.Flush();
                        }
                    }

                    return true;
                }
                catch (TimeoutException)
                {
                    Thread.Sleep(25);
                }
                catch (IOException)
                {
                    Thread.Sleep(25);
                }
            }

            return false;
        }

        /// <summary>
        /// Adds a received path while keeping aggregate order and uniqueness
        /// </summary>
        /// <param name="raw">Path received from another process</param>
        /// <param name="collected">Ordered aggregate owned by the collector</param>
        /// <param name="seen">Case-insensitive set shared by the collector</param>
        private static void AddPath(string raw, IList<string> collected, ISet<string> seen)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            string path = raw.Trim();
            try
            {
                path = Path.GetFullPath(path);
            }
            catch (ArgumentException)
            {
            }
            catch (NotSupportedException)
            {
            }
            catch (PathTooLongException)
            {
                return;
            }

            if (seen.Add(path))
            {
                collected.Add(path);
            }
        }
    }
}
