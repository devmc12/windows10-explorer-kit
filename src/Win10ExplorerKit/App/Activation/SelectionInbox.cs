// Receives complete bounded shell selections before exposing them to a feature
using System;
using System.Collections.Generic;
using System.Linq;

namespace Win10ExplorerKit.App.Activation
{
    internal sealed class SelectionInbox
    {
        // Bound complete selections independently of frame sizes
        internal const int MaximumItems = 10000;
        // Bound unfinished transfers
        private const int MaximumBatches = 16;
        // Bound retained UTF-16 path characters
        private const int MaximumCharacters = 4000000;
        // Retain replay identities for the current process lifetime
        private const int MaximumCompletions = 65536;
        // Expire interrupted transfers after sixty seconds
        private const int ExpirySeconds = 60;
        private readonly string _feature;
        private readonly Func<ActivationRequest, bool> _validate, _accept;
        private readonly Dictionary<string, Batch> _pending = new Dictionary<string, Batch>();
        private readonly HashSet<string> _completed = new HashSet<string>();
        private sealed class Batch
        {
            internal ActivationRequest Header;
            internal List<string> Paths = new List<string>();
            internal int Sequence, Characters;
            internal DateTime Expires;
        }

        /// <summary>Creates a dispatcher-owned receiver for one fixed feature</summary>
        /// <param name="feature">Action suffix</param><param name="validate">Allowed header operations</param><param name="accept">Complete selection consumer</param>
        internal SelectionInbox(string feature, Func<ActivationRequest, bool> validate, Func<ActivationRequest, bool> accept)
        { _feature = feature; _validate = validate; _accept = accept; }

        /// <summary>Discards expired partial selections without invoking a feature</summary>
        internal void Sweep()
        {
            foreach (string id in _pending.Where(pair => pair.Value.Expires <= DateTime.UtcNow).Select(pair => pair.Key).ToArray()) _pending.Remove(id);
        }

        /// <summary>Checks ordering, totals and replay identities before accepting complete work</summary>
        /// <param name="request">Transport-validated frame</param><returns>Acceptance status</returns>
        internal int Receive(ActivationRequest request)
        {
            Sweep();
            if (request == null || !Guid.TryParseExact(request.BatchId, "N", out _) || request.Sequence < 0) return -1;
            if (_completed.Contains(request.BatchId)) return 0;
            if (request.Action == "begin-" + _feature)
            {
                if (_pending.ContainsKey(request.BatchId) || _pending.Count >= MaximumBatches || _completed.Count + _pending.Count >= MaximumCompletions ||
                    request.Total < 1 || request.Total > MaximumItems || !_validate(request)) return -1;
                _pending.Add(request.BatchId, new Batch { Header = request, Expires = DateTime.UtcNow.AddSeconds(ExpirySeconds) }); return 0;
            }
            if (!_pending.TryGetValue(request.BatchId, out var batch)) return -1;
            if (request.Action == "append-" + _feature)
            {
                if (request.Sequence != batch.Sequence || request.Paths == null || request.Paths.Any(string.IsNullOrWhiteSpace) ||
                    batch.Paths.Count + request.Paths.Length > batch.Header.Total || batch.Characters + request.Paths.Sum(path => (long)path.Length) > MaximumCharacters)
                { _pending.Remove(request.BatchId); return -1; }
                batch.Paths.AddRange(request.Paths); batch.Characters += request.Paths.Sum(path => path.Length); batch.Sequence++;
                batch.Expires = DateTime.UtcNow.AddSeconds(ExpirySeconds); return 0;
            }
            _pending.Remove(request.BatchId);
            if (request.Action != "end-" + _feature || request.Sequence != batch.Sequence || batch.Paths.Count != batch.Header.Total) return -1;
            var complete = new ActivationRequest { Action = _feature, Operation = batch.Header.Operation, Mask = batch.Header.Mask,
                BatchId = request.BatchId, Paths = batch.Paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
            _completed.Add(request.BatchId);
            if (!_accept(complete)) { _completed.Remove(request.BatchId); return -1; }
            return 0;
        }
    }
}
