using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Backup.Core;

namespace Backup.Desktop
{
    public sealed class TaskPolicyReferenceSnapshot
    {
        public string Key;
        public List<long[]> FileArchives = new List<long[]>();
    }

    public sealed partial class DesktopBackend
    {
        private sealed class TaskPolicyReferences
        {
            internal string Key;
            internal ISet<long> Archives;
            internal IList<long[]> FileArchives;
        }

        private readonly Dictionary<string, TaskPolicyReferences> taskPolicyReferences = new Dictionary<string, TaskPolicyReferences>();
        private TaskPolicyReferences NodePolicyReferences(BackupNode node, NodeFileDatabase files = null)
        {
            string key = HistoricalNodeKey(node);
            TaskPolicyReferences cached;
            lock (taskPolicyReferences)
                if (taskPolicyReferences.TryGetValue(node.TaskId, out cached) && cached.Key == key)
                    return cached;
            string setting = "latest_node_policy_refs_v1:" + node.TaskId;
            bool verified = files != null;
            if (files == null)
            {
                var snapshot = JsonSettings.Decode(Catalog.GetSetting(setting), new TaskPolicyReferenceSnapshot());
                if (snapshot.Key == key && snapshot.FileArchives != null && snapshot.FileArchives.All(ids => ids != null && ids.Length > 0))
                {
                    cached = new TaskPolicyReferences
                    {
                        Key = key,
                        Archives = new HashSet<long>(snapshot.FileArchives.SelectMany(ids => ids).Concat(new[] { node.ArchiveId })),
                        FileArchives = snapshot.FileArchives
                    };
                    lock (taskPolicyReferences)
                        taskPolicyReferences[node.TaskId] = cached;
                    return cached;
                }
                // Older catalogs can reuse their working-file metadata. This reads
                // neither a version database nor archive content during a check.
                if (Catalog.WorkingNodeBasis(node.TaskId) != node.Id + ":" + node.Revision)
                    return null;
                files = Catalog.CaptureNode(node.TaskId, node.Id, node.CreatedUtc);
                if (files.Files.Count == 0)
                    return null;
            }
            // Unchanged files in the same packages share a policy calculation.
            var primaryOnly = new HashSet<long>();
            var combinations = new Dictionary<string, long[]>(StringComparer.Ordinal);
            foreach (var file in files.Files)
            {
                if (file.Replicas == null || file.Replicas.Count == 0)
                {
                    primaryOnly.Add(file.ArchiveId);
                    continue;
                }
                var ids = new[] { file.ArchiveId }.Concat(file.Replicas.Select(copy => copy.ArchiveId).OrderBy(id => id)).ToArray();
                combinations[string.Join(",", ids)] = ids;
            }
            var fileArchives = primaryOnly.Select(id => new[] { id }).Concat(combinations.Values).ToList();
            var references = new TaskPolicyReferences
            {
                Key = key,
                Archives = new HashSet<long>(fileArchives.SelectMany(ids => ids).Concat(new[] { node.ArchiveId })),
                FileArchives = fileArchives
            };
            if (verified)
            {
                lock (taskPolicyReferences)
                    taskPolicyReferences[node.TaskId] = references;
                var latest = Catalog.GetNodes(node.TaskId).FirstOrDefault();
                if (latest != null && HistoricalNodeKey(latest) == key)
                {
                    string encoded = JsonSettings.Encode(new TaskPolicyReferenceSnapshot { Key = key, FileArchives = fileArchives });
                    if (Catalog.GetSetting(setting) != encoded)
                        Catalog.SetSetting(setting, encoded);
                }
            }
            return references;
        }

        private bool TaskTargetsRecorded(BackupTaskDefinition task, BackupNode latest, NodeFileDatabase files)
        {
            if (latest == null || files == null || task.TargetIds.Count == 0 || task.PendingTargetReplacement)
                return false;
            var recorded = Catalog.RecordedArchivePolicyRoots(task.Id);
            var references = NodePolicyReferences(latest, files);
            ISet<string> roots;
            return recorded.TryGetValue(latest.ArchiveId, out roots) && roots.IsSupersetOf(task.TargetIds) &&
                references.FileArchives.All(ids => RecordedFileRoots(ids, recorded).IsSupersetOf(task.TargetIds));
        }

        private bool ArchiveTargetsRecorded(long archiveId, IEnumerable<string> roots)
        {
            if (roots == null)
                return true;
            var recorded = Catalog.GetReplicaPools(archiveId).Select(pool => pool.GroupId).ToList();
            if (recorded.Count == 0)
                recorded = Catalog.VolumePlacements(archiveId).Select(place => place.GroupId).ToList();
            return !roots.Except(recorded, StringComparer.Ordinal).Any();
        }

        private void RememberPolicyReferencesOnTargetAddition(WorkspaceDefinition workspace)
        {
            var previous = JsonSettings.Decode(Catalog.GetSetting("workspace_v3"), new WorkspaceDefinition()).Tasks.ToDictionary(task => task.Id);
            foreach (var task in workspace.Tasks.Where(task => !task.Deleted && !task.PendingTargetReplacement))
            {
                BackupTaskDefinition before;
                if (!previous.TryGetValue(task.Id, out before) || !task.TargetIds.Except(before.TargetIds, StringComparer.Ordinal).Any())
                    continue;
                var latest = Catalog.GetNodes(task.Id).FirstOrDefault();
                if (latest == null || NodePolicyReferences(latest) != null)
                    continue;
                try
                {
                    var files = ReadCachedNodeDatabase(latest);
                    if (files != null)
                        NodePolicyReferences(latest, files);
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is UnauthorizedAccessException))
                        throw;
                    RuntimeDiagnostics.Record("Backup.Desktop/TaskTargetPolicy.cs:RememberPolicyReferencesOnTargetAddition", error);
                }
            }
        }

        private Dictionary<long, List<string>> LatestArchiveTargets(WorkspaceDefinition workspace, ISet<string> taskIds,
            IDictionary<long, ISet<string>> recorded = null, Action<BackupTaskDefinition> unresolved = null, Func<BackupNode, TaskPolicyReferences> resolve = null,
            IntegritySelection selection = null)
        {
            var result = new Dictionary<long, List<string>>();
            recorded = recorded ?? Catalog.RecordedArchivePolicyRoots();
            foreach (var task in workspace.Tasks.Where(task => !task.Deleted && !task.PendingTargetReplacement && task.TargetIds.Count > 0 &&
                (taskIds == null || taskIds.Contains(task.Id))))
            {
                var latest = Catalog.GetNodes(task.Id).FirstOrDefault();
                if (latest == null)
                    continue;
                List<string> selected = selection == null ? task.TargetIds : selection.TaskRoots[task.Id];
                if (selected.Count == 0 || selection != null && !selection.Includes(latest.ArchiveId))
                    continue;
                var references = NodePolicyReferences(latest);
                if (references == null && resolve != null)
                    references = resolve(latest);
                if (references == null && unresolved != null)
                    unresolved(task);
                var ids = references == null ? new HashSet<long> { latest.ArchiveId } : references.Archives;
                foreach (long id in ids)
                {
                    if (selection != null && !selection.Includes(id))
                        continue;
                    List<string> roots;
                    if (!result.TryGetValue(id, out roots))
                        result[id] = roots = new List<string>();
                    ISet<string> own;
                    if (recorded.TryGetValue(id, out own))
                        roots.AddRange(own.Where(root => (selection == null || selected.Contains(root)) && !roots.Contains(root)));
                }
                if (selection != null)
                    result[latest.ArchiveId] = new List<string>(selected);
                var metadata = result[latest.ArchiveId];
                metadata.AddRange(selected.Where(root => !metadata.Contains(root)));
                if (references != null)
                    foreach (var fileArchives in references.FileArchives)
                    {
                        List<string> roots;
                        if (!result.TryGetValue(fileArchives[0], out roots))
                            continue;
                        var missing = selected.Except(RecordedFileRoots(fileArchives, recorded), StringComparer.Ordinal);
                        roots.AddRange(missing.Where(root => !roots.Contains(root)));
                    }
            }
            return result;
        }

        private bool SelectionCoversArchive(ArchiveSummary archive, AllBackupCheckResult review, StorageTopology topology)
        {
            var selection = review.Selection;
            var roots = selection.ArchiveRoots[archive.ArchiveId];
            if (roots.Count > 0)
                return roots.SelectMany(root => topology.ResolveDestinations(root, false)).Any(review.UnavailableRepositories.Contains) ||
                    Catalog.CoversArchivePolicy(archive.ArchiveId, topology.Scope(roots), roots.Count);
            // A historical archive originally written only to a removed target
            // still needs a usable copy. New targets are required only for the latest version.
            return selection.TaskRoots[selection.Owners[archive.ArchiveId]].Any(root => topology.ResolveDestinations(root, false).Any(review.UnavailableRepositories.Contains) ||
                Catalog.CoversArchivePolicy(archive.ArchiveId, topology.Scope(new[] { root }), 1));
        }

        private static IntegrityFinding MissingTargetCopies(ArchiveSummary archive)
        {
            return new IntegrityFinding {
                ArchiveId = archive.ArchiveId,
                ArchiveLevel = true,
                Destination = "",
                Name = archive.ArchiveName,
                Status = "redundancy-shortfall",
                RepairAction = "replace",
                RequiresManualRepairConfirmation = true
            };
        }

        private void ReviewLatestTaskTargets(AllBackupCheckResult review, StorageTopology topology, WorkspaceDefinition workspace = null,
            Func<BackupNode, TaskPolicyReferences> resolve = null)
        {
            var recorded = Catalog.RecordedArchivePolicyRoots(review.TaskIds != null && review.TaskIds.Count == 1 ? review.TaskIds[0] : null);
            var scope = review.TaskIds == null ? null : new HashSet<string>(review.TaskIds);
            review.UnresolvedTaskPolicies.Clear();
            var latestTargets = LatestArchiveTargets(workspace ?? WorkspaceMigration.Load(Catalog), scope, recorded,
                task => review.UnresolvedTaskPolicies.Add(task.Name), resolve, review.Selection);
            var findings = review.Findings.Where(item => !item.ArchiveLevel).ToLookup(item => item.ArchiveId);
            foreach (var pair in latestTargets)
            {
                ISet<string> roots;
                // Missing ownership is handled by the existing manifest/reference
                // diagnostics; it is not evidence of a newly selected target.
                if (pair.Value.Count == 0 || !recorded.TryGetValue(pair.Key, out roots) || roots.IsSupersetOf(pair.Value))
                    continue;
                var archive = Catalog.GetArchive(pair.Key);
                if (review.ObsoleteIds.Contains(pair.Key) || review.ArchiveTasks != null && !review.ArchiveTasks.Contains(archive.TaskId) ||
                    archive.Status != "complete" && archive.Status != "repair-required" && archive.Status != "redundancy-shortfall" ||
                    !Catalog.HasCompleteArchiveManifest(pair.Key) || findings[pair.Key].Any(item => item.Status.StartsWith("unavailable", StringComparison.Ordinal)) ||
                    pair.Value.SelectMany(root => topology.ResolveDestinations(root, false)).Any(review.UnavailableRepositories.Contains) ||
                    Catalog.CoversArchivePolicy(pair.Key, topology.Scope(pair.Value), pair.Value.Count))
                    continue;
                if (archive.Status != "repair-required")
                    Catalog.RecordInspectedArchiveProblem(pair.Key);
                review.Findings.RemoveAll(item => item.ArchiveId == pair.Key && item.ArchiveLevel);
                review.Findings.Add(MissingTargetCopies(archive));
            }
        }
    }
}
