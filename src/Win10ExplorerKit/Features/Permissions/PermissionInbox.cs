// Adapts complete shell selections to fixed permission operations
using System;
using Win10ExplorerKit.App.Activation;

namespace Win10ExplorerKit.Features.Permissions
{
    internal sealed class PermissionInbox
    {
        // Keep the existing permission list bound shared with the shell receiver
        internal const int MaximumItems = SelectionInbox.MaximumItems;
        private readonly SelectionInbox _inbox;

        /// <summary>Accepts only complete fixed permission requests</summary>
        /// <param name="accept">Feature consumer</param>
        internal PermissionInbox(Func<PermissionRequest, bool> accept)
        {
            _inbox = new SelectionInbox("permissions", request => request.Operation == "manage" ||
                new PermissionRequest { Operation = request.Operation, Mask = request.Mask }.IsValid(),
                request => accept(new PermissionRequest { Operation = request.Operation, Mask = request.Mask, Paths = request.Paths,
                    ProfileRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) }));
        }

        /// <summary>Expires interrupted transfers</summary>
        internal void Sweep() => _inbox.Sweep();
        /// <summary>Processes one bounded frame</summary><param name="request">Activation frame</param><returns>Acceptance status</returns>
        internal int Receive(ActivationRequest request) => _inbox.Receive(request);
    }
}
