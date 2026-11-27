// Isolated release-check tests use fake HTTP responses and browser navigation
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.App;
using Win10ExplorerKit.Features.Updates;
using Win10ExplorerKit.Localization;
using Win10ExplorerKit.UI.ViewModels;

namespace Win10ExplorerKit.Tests.Features
{
    [TestClass]
    public sealed class UpdateTests
    {
        /// <summary>Reads file metadata including the packaging revision rather than AssemblyVersion</summary>
        [TestMethod]
        public void ProductVersionContainsPackagedRevision()
        {
            string expected = typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>().Version;
            Assert.AreEqual(expected, ProductInfo.FileVersion.ToString(4));
        }

        /// <summary>Accepts stable version tags and normalizes a missing packaging revision</summary>
        /// <param name="tag">Published tag</param><param name="expected">Normalized four-part version</param>
        [DataTestMethod]
        [DataRow("v2.3.0", "2.3.0.0")]
        [DataRow("2.2.0.12", "2.2.0.12")]
        [DataRow("V2.10.0", "2.10.0.0")]
        public void NormalizesReleaseVersions(string tag, string expected)
        {
            var release = new GitHubRelease(tag);
            Assert.AreEqual(expected, release.Version.ToString(4));
            Assert.AreEqual("https://github.com/devmc12/windows10-explorer-kit/releases/tag/" + tag, release.Page.AbsoluteUri);
        }

        /// <summary>Rejects preview tags and values that could redirect navigation away from the repository</summary>
        /// <param name="tag">Invalid tag</param>
        [DataTestMethod]
        [DataRow("v2.3.0-beta.1")]
        [DataRow("2.3")]
        [DataRow("../../another-repository")]
        [DataRow("https://example.invalid/release")]
        [DataRow("v2.3.0\n")]
        [DataRow("v99999999999.3.0")]
        public void RejectsInvalidReleaseTags(string tag) => Assert.ThrowsException<InvalidDataException>(() => new GitHubRelease(tag));

        /// <summary>Requests public release metadata without credentials and ignores arbitrary response links</summary>
        /// <returns>Completion after a fake response is parsed</returns>
        [TestMethod]
        public async Task UsesPublicApiAndDerivesTrustedPage()
        {
            var handler = new FakeHandler((request, token) =>
            {
                Assert.AreEqual("https://api.github.com/repos/devmc12/windows10-explorer-kit/releases/latest", request.RequestUri.AbsoluteUri);
                Assert.AreEqual(HttpMethod.Get, request.Method);
                Assert.IsNull(request.Headers.Authorization);
                StringAssert.Contains(request.Headers.UserAgent.ToString(), "Win10-Explorer-Kit/");
                Assert.IsTrue(request.Headers.Contains("X-GitHub-Api-Version"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"tag_name\":\"v2.3.0\",\"draft\":false,\"prerelease\":false,\"html_url\":\"https://example.invalid/\"}")
                });
            });
            GitHubRelease release = await new GitHubReleaseService().GetLatestAsync(CancellationToken.None, handler);
            Assert.AreEqual("https://github.com/devmc12/windows10-explorer-kit/releases/tag/v2.3.0", release.Page.AbsoluteUri);
            Assert.IsTrue(handler.Disposed);
        }

        /// <summary>Distinguishes an absent release from API failure and rejects draft or preview metadata</summary>
        /// <returns>Completion after isolated response checks</returns>
        [TestMethod]
        public async Task HandlesMissingInvalidAndRateLimitedResponses()
        {
            var service = new GitHubReleaseService();
            Assert.IsNull(await service.GetLatestAsync(CancellationToken.None, Response(HttpStatusCode.NotFound, "")));
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => service.GetLatestAsync(CancellationToken.None, Response(HttpStatusCode.Forbidden, "{}")));
            foreach (string body in new[] { "{}", "[]", "{\"tag_name\":\"v2.3.0\",\"draft\":true,\"prerelease\":false}", "{\"tag_name\":\"v2.3.0\",\"draft\":false,\"prerelease\":true}" })
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => service.GetLatestAsync(CancellationToken.None, Response(HttpStatusCode.OK, body)));
        }

        /// <summary>Limits both declared and streamed response sizes and honors request cancellation</summary>
        /// <returns>Completion after bounded transport checks</returns>
        [TestMethod]
        public async Task BoundsResponseAndCancelsTransport()
        {
            var service = new GitHubReleaseService();
            string oversized = new string(' ', GitHubReleaseService.MaximumResponseBytes + 1);
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => service.GetLatestAsync(CancellationToken.None, Response(HttpStatusCode.OK, oversized)));
            var streaming = new FakeHandler((request, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new UnknownLengthContent(new byte[GitHubReleaseService.MaximumResponseBytes + 1])
            }));
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => service.GetLatestAsync(CancellationToken.None, streaming));
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = new FakeHandler(async (request, token) =>
            {
                entered.SetResult(true);
                await Task.Delay(Timeout.Infinite, token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            using (var cancellation = new CancellationTokenSource())
            {
                Task check = service.GetLatestAsync(cancellation.Token, waiting);
                await entered.Task;
                cancellation.Cancel();
                try { await check; Assert.Fail("Cancelled request completed successfully"); }
                catch (OperationCanceledException) { }
                Assert.IsTrue(waiting.Disposed);
            }
        }

        /// <summary>Opens only newer releases and preserves four-part package comparison</summary>
        /// <returns>Completion of the isolated UI dispatcher</returns>
        [TestMethod]
        public Task OpensOnlyNewerReleases() => Run(async () =>
        {
            foreach (string tag in new[] { "v2.1.0", "v2.2.0", "v2.2.0.11", "v2.2.0.12", "v2.3.0", "v2.10.0" })
            {
                Uri opened = null;
                string feedback = null;
                var release = new GitHubRelease(tag);
                var current = new Version(2, 2, 0, 11);
                using (var model = new UpdateViewModel(text => feedback = text, token => Task.FromResult(release), page => opened = page, current))
                {
                    await model.CheckAsync();
                    Assert.AreEqual(release.Version > current, opened != null, tag);
                    Assert.AreEqual(opened == null, feedback != null, tag);
                    Assert.IsTrue(model.CanCheck);
                }
            }
        });

        /// <summary>Coalesces double clicks and suppresses navigation and feedback after stopping</summary>
        /// <returns>Completion of the isolated UI dispatcher</returns>
        [TestMethod]
        public Task SharesPendingCheckAndSuppressesLateResult() => Run(async () =>
        {
            int fetches = 0, opens = 0, notifications = 0;
            CancellationToken requestToken = default;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<GitHubRelease>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var model = new UpdateViewModel(text => notifications++, token =>
            {
                Interlocked.Increment(ref fetches);
                requestToken = token;
                entered.SetResult(true);
                return result.Task;
            }, page => opens++, new Version(2, 2, 0, 11)))
            {
                Task first = model.CheckAsync();
                Assert.AreSame(first, model.CheckAsync());
                Assert.IsTrue(model.IsChecking);
                Assert.IsFalse(model.CanCheck);
                await entered.Task;
                model.Stop();
                Assert.IsTrue(requestToken.IsCancellationRequested);
                result.SetResult(new GitHubRelease("v3.0.0"));
                await first;
                await model.CheckAsync();
                Assert.AreEqual(1, fetches);
                Assert.AreEqual(0, opens);
                Assert.AreEqual(0, notifications);
                Assert.IsFalse(model.CanCheck);
            }
        });

        /// <summary>Recovers the button after network failures and reports an absent release without navigation</summary>
        /// <returns>Completion of the isolated UI dispatcher</returns>
        [TestMethod]
        public Task ReportsFailureAndAllowsRetry() => Run(async () =>
        {
            int attempts = 0;
            string feedback = null;
            using (var model = new UpdateViewModel(text => feedback = text, token =>
            {
                if (++attempts == 1) throw new HttpRequestException();
                return Task.FromResult<GitHubRelease>(null);
            }, page => Assert.Fail("Browser should not open")))
            {
                await model.CheckAsync();
                Assert.AreEqual(TranslationService.T("updates.failed"), feedback);
                Assert.IsTrue(model.CanCheck);
                await model.CheckAsync();
                Assert.AreEqual(TranslationService.T("updates.noRelease"), feedback);
                Assert.AreEqual(2, attempts);
            }
        });

        /// <summary>Creates a response transport without accessing the network</summary>
        /// <param name="status">HTTP status</param><param name="body">JSON response body</param>
        /// <returns>Owned fake handler</returns>
        private static FakeHandler Response(HttpStatusCode status, string body) => new FakeHandler((request, token) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }));

        /// <summary>Runs view-model interactions on a dispatcher without starting the application or tray</summary>
        /// <param name="scenario">Isolated update scenario</param><returns>Dispatcher completion</returns>
        private static Task Run(Func<Task> scenario)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try { await scenario(); completion.SetResult(true); }
                    catch (Exception ex) { completion.SetException(ex); }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                }));
                Dispatcher.Run();
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return completion.Task;
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
            internal bool Disposed { get; private set; }

            /// <summary>Connects a fake transport callback</summary><param name="send">Response factory</param>
            internal FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) { _send = send; }

            /// <summary>Returns the scenario response</summary>
            /// <param name="request">Outgoing request</param><param name="token">Cancellation</param><returns>Fake response</returns>
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => _send(request, token);

            /// <summary>Records disposal of request-owned transport resources</summary><param name="disposing">Managed disposal</param>
            protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        }

        private sealed class UnknownLengthContent : HttpContent
        {
            private readonly byte[] _body;

            /// <summary>Creates a response whose size must be checked while streaming</summary><param name="body">Response bytes</param>
            internal UnknownLengthContent(byte[] body) { _body = body; }

            /// <summary>Omits Content-Length to exercise streamed size enforcement</summary>
            /// <param name="length">Unspecified length</param><returns>False for unknown length</returns>
            protected override bool TryComputeLength(out long length) { length = 0; return false; }

            /// <summary>Provides the response without buffering it through the HTTP client</summary><returns>Response stream</returns>
            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new MemoryStream(_body, false));

            /// <summary>Writes the fixture body when requested by the transport</summary>
            /// <param name="stream">Destination</param><param name="context">Transport context</param><returns>Write completion</returns>
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) => stream.WriteAsync(_body, 0, _body.Length);
        }
    }
}
