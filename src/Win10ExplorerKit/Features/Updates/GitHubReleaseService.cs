// Reads published release metadata without downloading or installing application files
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Win10ExplorerKit.Features.Updates
{
    internal sealed class GitHubRelease
    {
        // Only release pages belonging to this project can be opened
        private const string ReleasePagePrefix = "https://github.com/devmc12/windows10-explorer-kit/releases/tag/";

        public Version Version { get; }
        public Uri Page { get; }

        /// <summary>Validates a stable release tag and derives its official release page</summary>
        /// <param name="tag">Three or four numeric version components with an optional v prefix</param>
        internal GitHubRelease(string tag)
        {
            if (tag == null || tag.Length > 64 || !Regex.IsMatch(tag, @"\A[vV]?[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?\z") ||
                !System.Version.TryParse(tag.TrimStart('v', 'V'), out Version version))
                throw new InvalidDataException("Unsupported release version");
            Version = new Version(version.Major, version.Minor, version.Build, Math.Max(0, version.Revision));
            Page = new Uri(ReleasePagePrefix + Uri.EscapeDataString(tag));
        }
    }

    internal sealed class GitHubReleaseService
    {
        // Public stable-release metadata endpoint, requiring no account credentials
        private const string LatestReleaseUrl = "https://api.github.com/repos/devmc12/windows10-explorer-kit/releases/latest";
        // GitHub REST response contract used by the release reader
        private const string ApiVersion = "2026-03-10";
        // Maximum duration in seconds, including response-body reads
        private const int RequestTimeoutSeconds = 10;
        // Maximum metadata payload size in bytes
        internal const int MaximumResponseBytes = 1024 * 1024;

        /// <summary>Fetches the latest stable release with a bounded request and no automatic retries</summary>
        /// <param name="cancellationToken">Application shutdown cancellation</param>
        /// <param name="handler">Optional isolated HTTP transport owned by this request</param>
        /// <returns>Published release metadata, or null when no release is available</returns>
        internal async Task<GitHubRelease> GetLatestAsync(CancellationToken cancellationToken, HttpMessageHandler handler = null)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }))
            using (var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
                client.Timeout = Timeout.InfiniteTimeSpan;
                request.Headers.UserAgent.ParseAdd("Win10-Explorer-Kit/" + ProductInfo.FileVersion);
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
                using (HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                using (deadline.Token.Register(response.Dispose))
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (response.StatusCode == HttpStatusCode.NotFound) return null;
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > MaximumResponseBytes)
                        throw new InvalidDataException("Release metadata exceeds size limit");
                    using (Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = new MemoryStream())
                    {
                        var buffer = new byte[8192];
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, deadline.Token).ConfigureAwait(false)) > 0)
                        {
                            if (output.Length + count > MaximumResponseBytes)
                                throw new InvalidDataException("Release metadata exceeds size limit");
                            output.Write(buffer, 0, count);
                        }
                        deadline.Token.ThrowIfCancellationRequested();
                        var serializer = new JavaScriptSerializer { MaxJsonLength = MaximumResponseBytes, RecursionLimit = 32 };
                        var metadata = serializer.DeserializeObject(Encoding.UTF8.GetString(output.ToArray())) as Dictionary<string, object>;
                        if (metadata == null || !metadata.TryGetValue("draft", out object draft) || !(draft is bool) || (bool)draft ||
                            !metadata.TryGetValue("prerelease", out object prerelease) || !(prerelease is bool) || (bool)prerelease ||
                            !metadata.TryGetValue("tag_name", out object tag) || !(tag is string))
                            throw new InvalidDataException("Invalid stable release metadata");
                        return new GitHubRelease((string)tag);
                    }
                }
            }
        }
    }
}
