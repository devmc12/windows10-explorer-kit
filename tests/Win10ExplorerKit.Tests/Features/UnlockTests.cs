// Verifies unlock selection boundaries, transport limits and dispatcher-owned batch lifetime
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.App.Activation;
using Win10ExplorerKit.Features.Unlocking;
using Win10ExplorerKit.UI.ViewModels;
using Win10ExplorerKit.Windows.Unlocking;
using Win10ExplorerKit.Windows.Permissions;

namespace Win10ExplorerKit.Tests.Features
{
    [TestClass]
    public sealed class UnlockTests
    {
        /// <summary>Does not mistake a replaced pathname for the original selected file</summary>
        [TestMethod]
        public void DifferentKnownFileIdentitiesOverrideMatchingNames()
        {
            var target = new UnlockTarget { NativePath = @"\Device\Disk\file", Identity = "volume:original" };
            Assert.IsFalse(UnlockMatching.Matches(target, target.NativePath, "volume:replacement"));
            Assert.IsTrue(UnlockMatching.Matches(target, @"\Device\Disk\alias", target.Identity));
            Assert.IsTrue(UnlockMatching.Matches(target, target.NativePath, null));
        }

        /// <summary>Rejects unavailable file IDs and distinguishes cloned disk serial numbers</summary>
        [TestMethod]
        public void FileIdentitiesRemainScopedToNativeVolumes()
        {
            var info = new PermissionNative.FileInformation { Volume = 123, IndexLow = 456 };
            Assert.AreNotEqual(UnlockInspection.FileIdentity(info, @"\Device\HarddiskVolume1\file"),
                UnlockInspection.FileIdentity(info, @"\Device\HarddiskVolume2\file"));
            Assert.AreEqual(UnlockInspection.FileIdentity(info, @"\Device\HarddiskVolume1\file"),
                UnlockInspection.FileIdentity(info, @"\device\harddiskvolume1\alias"));
            info.IndexLow = 0;
            Assert.IsNull(UnlockInspection.FileIdentity(info, @"\Device\HarddiskVolume1\file"));
        }

        /// <summary>Preserves unsigned address bits on both supported native architectures</summary>
        [TestMethod]
        public void NativeAddressesRoundTripWithoutSignExtension()
        {
            // Exercise an address above the signed 32-bit range
            const ulong address = 0xF0000000;
            Assert.AreEqual(address, UnlockProbe.Value(UnlockProbe.Pointer(address)));
        }

        /// <summary>Includes descendants without matching similarly prefixed directories</summary>
        [TestMethod]
        public void DirectoryMatchingUsesCompleteBoundaries()
        {
            var target = new UnlockTarget { Directory = true, NativePath = @"\Device\Disk\资料" };
            Assert.IsTrue(UnlockMatching.Matches(target, @"\device\disk\资料", null));
            Assert.IsTrue(UnlockMatching.Matches(target, @"\Device\Disk\资料\child\file.txt", null));
            Assert.IsFalse(UnlockMatching.Matches(target, @"\Device\Disk\资料-other\file.txt", null));
            Assert.IsFalse(UnlockMatching.Matches(target, @"\Device\Other\资料\file.txt", null));
            target.Reason = "unlock.link";
            Assert.IsFalse(UnlockMatching.Matches(target, target.NativePath, null));
        }

        /// <summary>Matches alternate hard-link names through the validated file identity</summary>
        [TestMethod]
        public void FileIdentityMatchesAliasesWithoutExpandingDirectories()
        {
            var target = new UnlockTarget { NativePath = @"\Device\Disk\one.txt", Identity = "volume:index" };
            Assert.IsTrue(UnlockMatching.Matches(target, @"\Device\Disk\alias.txt", "volume:index"));
            Assert.IsFalse(UnlockMatching.Matches(target, @"\Device\Disk\alias.txt", "other:index"));
            target.Directory = true;
            Assert.IsFalse(UnlockMatching.Matches(target, @"\Device\Disk\alias.txt", "volume:index"));
        }

        /// <summary>Rejects arbitrary operations and excessive or relative targets</summary>
        [TestMethod]
        public void RequestsOnlyAcceptFixedOperationsAndBoundedPaths()
        {
            var request = new UnlockRequest { Operation = "force", Paths = new[] { @"C:\fixture\file.txt" } };
            Assert.IsTrue(request.IsValid());
            request.Operation = "terminate-pid"; Assert.IsFalse(request.IsValid());
            request.Operation = "scan"; request.Paths = new[] { "relative.txt" }; Assert.IsFalse(request.IsValid());
            request.Paths = Enumerable.Repeat(@"C:\fixture", UnlockRequest.MaximumTargets + 1).ToArray();
            Assert.IsFalse(request.IsValid());
        }

        /// <summary>Requires complete ordered transfers and suppresses replay after successful acceptance</summary>
        [TestMethod]
        public void UnlockInboxDoesNotExposePartialOrRepeatedSelections()
        {
            var accepted = new List<ActivationRequest>();
            var inbox = new SelectionInbox("unlock", frame => frame.Operation == "scan", frame => { accepted.Add(frame); return true; });
            string id = Guid.NewGuid().ToString("N");
            var begin = new ActivationRequest { Action = "begin-unlock", Operation = "scan", BatchId = id, Total = 2 };
            Assert.AreEqual(0, inbox.Receive(begin));
            Assert.AreEqual(0, inbox.Receive(new ActivationRequest { Action = "append-unlock", BatchId = id, Paths = new[] { @"C:\a", @"C:\A" } }));
            Assert.AreEqual(0, accepted.Count);
            var end = new ActivationRequest { Action = "end-unlock", BatchId = id, Sequence = 1 };
            Assert.AreEqual(0, inbox.Receive(end));
            Assert.AreEqual(1, accepted.Single().Paths.Length);
            Assert.AreEqual(0, inbox.Receive(begin)); Assert.AreEqual(0, inbox.Receive(end));
            Assert.AreEqual(1, accepted.Count);
            string incomplete = Guid.NewGuid().ToString("N");
            Assert.AreEqual(0, inbox.Receive(new ActivationRequest { Action = "begin-unlock", Operation = "scan", BatchId = incomplete, Total = 2 }));
            Assert.AreEqual(-1, inbox.Receive(new ActivationRequest { Action = "end-unlock", BatchId = incomplete }));
            Assert.AreEqual(1, accepted.Count);
            Assert.AreEqual(-1, inbox.Receive(new ActivationRequest { Action = "begin-unlock", Operation = "force", BatchId = Guid.NewGuid().ToString("N"), Total = 1 }));
        }

        /// <summary>Rejects truncated and oversized data before allocating unbounded bodies</summary>
        /// <returns>Frame validation completion</returns>
        [TestMethod]
        public async Task UnlockFramesRejectTruncationAndOversize()
        {
            using (var stream = new MemoryStream())
            {
                UnlockWire.Write(stream, new UnlockFrame { Command = "append", Paths = new[] { @"C:\中文 空格\file.txt" } });
                stream.Position = 0;
                CollectionAssert.AreEqual(new[] { @"C:\中文 空格\file.txt" }, (await UnlockWire.ReadAsync(stream)).Paths);
            }
            using (var truncated = new MemoryStream(BitConverter.GetBytes(100)))
                await Assert.ThrowsExceptionAsync<EndOfStreamException>(() => UnlockWire.ReadAsync(truncated));
            using (var oversized = new MemoryStream(BitConverter.GetBytes(UnlockWire.MaximumFrameBytes + 1)))
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => UnlockWire.ReadAsync(oversized));
        }

        /// <summary>Captures all listed targets while keeping later additions outside an active mutation</summary>
        /// <returns>Isolated dispatcher scenario completion</returns>
        [TestMethod]
        public Task ViewModelSerializesQueriesAndFixedMutationScopes() => OnDispatcher(async () =>
        {
            var requests = new List<UnlockRequest>();
            var pending = new Queue<TaskCompletionSource<UnlockReport>>();
            var model = new UnlockViewModel(message => { }, (request, progress, token) =>
            {
                requests.Add(request); var completion = new TaskCompletionSource<UnlockReport>();
                pending.Enqueue(completion); return completion.Task;
            });
            Assert.IsFalse(model.Force);
            model.AddPaths(new[] { @"C:\fixture\a.txt", @"C:\fixture\A.txt" });
            Assert.AreEqual(1, model.Rows.Count); Assert.AreEqual("scan", requests.Single().Operation);
            Complete(pending.Dequeue(), requests.Last()); await model.Completion;
            model.AddPaths(new[] { @"C:\fixture\b.txt" });
            Complete(pending.Dequeue(), requests.Last()); await model.Completion;
            model.Apply(); Assert.AreEqual("unlock", requests.Last().Operation);
            CollectionAssert.AreEqual(new[] { @"C:\fixture\a.txt", @"C:\fixture\b.txt" }, requests.Last().Paths);
            model.AddPaths(new[] { @"C:\fixture\c.txt" });
            Assert.AreEqual(3, requests.Count);
            Complete(pending.Dequeue(), requests.Last());
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.AreEqual("scan", requests.Last().Operation);
            CollectionAssert.AreEqual(new[] { @"C:\fixture\c.txt" }, requests.Last().Paths);
            Complete(pending.Dequeue(), requests.Last()); await model.Completion;
            Assert.AreEqual(3, model.SnapshotTargets().Length);
            model.Clear(); Assert.AreEqual(0, model.Rows.Count); Assert.IsFalse(model.CanApply);
            model.Stop(); Assert.IsFalse(model.AddPaths(new[] { @"C:\fixture\d.txt" }));
        });

        /// <summary>Publishes a read-only fake result without opening any filesystem object</summary>
        /// <param name="completion">Pending fake worker</param><param name="request">Captured request</param>
        private static void Complete(TaskCompletionSource<UnlockReport> completion, UnlockRequest request) => completion.SetResult(new UnlockReport {
            Results = request.Paths.Select(path => new UnlockResult { Path = path, Reason = "unlock.free" }).ToList() });

        /// <summary>Runs page lifetime checks on a dedicated STA without starting the real application</summary>
        /// <param name="action">Scenario</param><returns>Observed completion</returns>
        private static Task OnDispatcher(Func<Task> action)
        {
            var completion = new TaskCompletionSource<bool>();
            var thread = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try { await action(); completion.TrySetResult(true); }
                    catch (Exception error) { completion.TrySetException(error); }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                }));
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
            return completion.Task;
        }
    }
}
