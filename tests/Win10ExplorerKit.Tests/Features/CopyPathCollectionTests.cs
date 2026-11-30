// Verifies bounded shell collection without accessing the system clipboard
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.Features.CopyPaths;

namespace Win10ExplorerKit.Tests.Features
{
    [TestClass]
    public class CopyPathCollectionTests
    {
        /// <summary>
        /// Verifies idle and unterminated clients cannot prevent collection from completing
        /// </summary>
        /// <param name="sendPartial">Whether to send an unfinished path before stalling</param>
        /// <returns>The asynchronous verification operation</returns>
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [Timeout(10000)]
        public async Task StalledClientRetainsEarlierPathsAndReleasesPipe(bool sendPartial)
        {
            using (var server = Connect(out var client))
            using (client)
            {
                var paths = new List<string> { @"C:\Example\earlier.txt" };
                var seen = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
                var handle = server.SafePipeHandle;
                var receive = CopyPathService.ReceivePathsAsync(server, Stopwatch.StartNew(), 4096, paths, seen);
                if (sendPartial)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(@"C:\Example\unfinished");
                    await client.WriteAsync(bytes, 0, bytes.Length);
                }
                Assert.AreSame(receive, await Task.WhenAny(receive, Task.Delay(3000)));
                await receive;
                CollectionAssert.AreEqual(new[] { @"C:\Example\earlier.txt" }, paths);
                Assert.IsTrue(handle.IsClosed);
            }
        }

        /// <summary>
        /// Verifies UTF-8 paths and duplicates from a completed payload are handled normally
        /// </summary>
        /// <returns>The asynchronous verification operation</returns>
        [TestMethod]
        [Timeout(10000)]
        public async Task CompletePayloadPreservesUnicodeAndDeduplicates()
        {
            using (var server = Connect(out var client))
            {
                var paths = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var receive = CopyPathService.ReceivePathsAsync(server, Stopwatch.StartNew(), 4096, paths, seen);
                using (client)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes("\uFEFFC:\\Example\\中文 file.txt\r\nC:\\Example\\other.txt\r\nC:\\EXAMPLE\\OTHER.TXT\r\n");
                    await client.WriteAsync(bytes, 0, bytes.Length);
                }
                await receive;
                CollectionAssert.AreEqual(new[] { @"C:\Example\中文 file.txt", @"C:\Example\other.txt" }, paths);
            }
        }

        /// <summary>
        /// Verifies an oversized payload is rejected without accepting a partial selection
        /// </summary>
        /// <returns>The asynchronous verification operation</returns>
        [TestMethod]
        [Timeout(10000)]
        public async Task OversizedPayloadExhaustsBudgetWithoutAddingPaths()
        {
            using (var server = Connect(out var client))
            using (client)
            {
                var paths = new List<string>();
                var receive = CopyPathService.ReceivePathsAsync(server, Stopwatch.StartNew(), 64,
                    paths, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                byte[] bytes = Encoding.UTF8.GetBytes("C:\\Example\\complete.txt\r\n" + new string('a', 100));
                Task write = client.WriteAsync(bytes, 0, bytes.Length);
                Assert.AreEqual(64, await receive);
                server.Dispose();
                try { await write; }
                catch (IOException) { }
                Assert.AreEqual(0, paths.Count);
            }
        }

        /// <summary>
        /// Verifies the receiver uses the existing deadline rather than granting another collection window
        /// </summary>
        /// <returns>The asynchronous verification operation</returns>
        [TestMethod]
        [Timeout(10000)]
        public async Task ExpiredCollectionClockDoesNotStartAnotherRead()
        {
            using (var server = Connect(out var client))
            using (client)
            {
                var clock = Stopwatch.StartNew();
                await Task.Delay(800);
                var receive = CopyPathService.ReceivePathsAsync(server, clock, 4096,
                    new List<string>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                Assert.IsTrue(receive.IsCompleted);
                Assert.AreEqual(0, await receive);
            }
        }

        /// <summary>
        /// Creates an isolated connected pipe pair for a single test
        /// </summary>
        /// <param name="client">Connected writer owned by the caller</param>
        /// <returns>The asynchronous server owned by the caller</returns>
        private static NamedPipeServerStream Connect(out NamedPipeClientStream client)
        {
            string name = "Win10ExplorerKit.CopyTests." + Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(name, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
            try
            {
                Task connection = server.WaitForConnectionAsync();
                client.Connect(1000);
                connection.GetAwaiter().GetResult();
                return server;
            }
            catch
            {
                client.Dispose();
                server.Dispose();
                throw;
            }
        }
    }
}
