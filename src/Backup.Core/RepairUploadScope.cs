using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;

namespace Backup.Core
{
    public sealed class RepositoryCapacityException : IOException
    {
        public RepositoryCapacityException(string reason, Exception inner = null) : base(reason, inner)
        {
        }
    }

    public sealed class RepairUploadSkippedException : IOException
    {
        internal RepairUploadSkippedException(string message, Exception rejection = null) : base(message, rejection)
        {
        }

        internal bool Rejected
        {
            get { return InnerException != null; }
        }
    }

    public sealed class RepairUploadScope
    {
        private readonly IDictionary<string, string> names, protocols;
        private readonly ConcurrentDictionary<string, string> skipped = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private readonly Action<string> report;

        public RepairUploadScope(StorageTopology topology, Action<string> report)
        {
            names = topology.Groups.Where(g => g.Id.StartsWith("single:", StringComparison.Ordinal)).ToDictionary(g => g.Id.Substring(7), g => g.Name);
            protocols = topology.Destinations.ToDictionary(d => d.Id, d => d.Protocol);
            this.report = report;
        }

        public IEnumerable<string> Messages
        {
            get { return skipped.Values.OrderBy(message => message, StringComparer.Ordinal); }
        }

        public bool IsBlocked(string destination)
        {
            return skipped.ContainsKey(destination);
        }

        internal void RequireWritable(string destination)
        {
            string message;
            if (skipped.TryGetValue(destination, out message))
                throw new RepairUploadSkippedException(message);
        }

        internal RepairUploadSkippedException BlockIfCapacityError(string destination, Exception error)
        {
            string protocol;
            protocols.TryGetValue(destination, out protocol);
            string reason = CapacityReason(error, protocol);
            if (reason == null)
                return null;

            string name;
            if (!names.TryGetValue(destination, out name) || string.IsNullOrWhiteSpace(name))
                name = destination;
            string message = "仓库「" + name + "」容量不足，本轮跳过该仓库剩余的补传和重试，待修复项保留。" + reason.Replace('\r', ' ').Replace('\n', ' ');
            if (skipped.TryAdd(destination, message) && report != null)
                report(message);
            return new RepairUploadSkippedException(skipped[destination], error);
        }

        private static string CapacityReason(Exception error, string protocol)
        {
            bool fileSystem = protocol != null && RepositoryModules.IsFileSystem(protocol);
            for (var current = error; current != null; current = current.InnerException)
            {
                if (current is RepositoryCapacityException)
                    return current.Message;
                var remote = current as RemoteTransferException;
                if (remote != null && remote.Protocol == "WebDAV" && remote.StatusCode == 507)
                    return "WebDAV 返回 HTTP 507（存储空间不足）。";
                var web = current as WebException;
                var response = web == null ? null : web.Response as HttpWebResponse;
                if (protocol == "webdav" && response != null && (int)response.StatusCode == 507)
                    return "WebDAV 返回 HTTP 507（存储空间不足）。";
                if (current is IOException && fileSystem)
                    switch (current.HResult)
                    {
                        case unchecked((int)0x80070027): // ERROR_HANDLE_DISK_FULL
                        case unchecked((int)0x80070070): // ERROR_DISK_FULL
                            return "Windows 返回磁盘空间不足。";
                        case unchecked((int)0x8007050F): // ERROR_DISK_QUOTA_EXCEEDED
                            return "Windows 返回磁盘配额超限。";
                    }
            }

            return null;
        }
    }
}
