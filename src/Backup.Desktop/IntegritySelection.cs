using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Backup.Core;

namespace Backup.Desktop
{
    internal sealed class IntegritySelection
    {
        internal readonly Dictionary<long, List<string>> ArchiveRoots = new Dictionary<long, List<string>>();
        internal readonly HashSet<string> Repositories = new HashSet<string>(StringComparer.Ordinal);
        internal readonly Dictionary<string, List<string>> TaskRoots = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> TaskRepositories = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> TaskTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<long, string> Owners = new Dictionary<long, string>();
        internal string Configuration;

        internal bool Includes(long archiveId)
        {
            return Owners.ContainsKey(archiveId);
        }

        internal bool Includes(long archiveId, string destination)
        {
            string owner;
            return Owners.TryGetValue(archiveId, out owner) && TaskRepositories[owner].Contains(destination);
        }

        internal bool IncludesUnregisteredName(string name, string destination)
        {
            if (name.StartsWith("catalog-", StringComparison.OrdinalIgnoreCase))
                return TaskRepositories.ContainsKey("__catalog__") && TaskRepositories["__catalog__"].Contains(destination);
            foreach (var tag in TaskTags)
                if (name.StartsWith("data-" + tag.Key + "-", StringComparison.OrdinalIgnoreCase))
                {
                    HashSet<string> members;
                    return TaskRepositories.TryGetValue(tag.Value, out members) && members.Contains(destination);
                }
            return true;
        }
    }

    public sealed partial class DesktopBackend
    {
        private IntegritySelection SelectIntegrityBackups(StorageTopology topology, ISet<string> taskIds, WorkspaceDefinition workspace = null)
        {
            workspace = workspace ?? WorkspaceMigration.Load(Catalog);
            var selection = new IntegritySelection();
            var archives = Catalog.ListArchives(true).Where(a => a.Status != "cleaned").ToLookup(a => a.TaskId);
            var recorded = Catalog.RecordedArchivePolicyRoots();
            var activeGroups = new HashSet<string>(topology.Groups.Where(group => !group.Retired).Select(group => group.Id), StringComparer.Ordinal);
            Func<IEnumerable<string>, List<string>> validRoots = values => values.Where(activeGroups.Contains).Distinct(StringComparer.Ordinal).ToList();
            Action<string, List<string>> addTargets = (id, roots) =>
            {
                var members = new HashSet<string>(roots.SelectMany(root => topology.ResolveDestinations(root, false)), StringComparer.Ordinal);
                selection.TaskRoots.Add(id, roots);
                selection.TaskRepositories.Add(id, members);
                selection.Repositories.UnionWith(members);
            };
            Action<long, string> addArchive = (id, owner) =>
            {
                if (id <= 0 || selection.Owners.ContainsKey(id) || selection.TaskRepositories[owner].Count == 0)
                    return;
                selection.Owners.Add(id, owner);
                ISet<string> previous;
                selection.ArchiveRoots.Add(id, recorded.TryGetValue(id, out previous)
                    ? selection.TaskRoots[owner].Where(previous.Contains).ToList() : new List<string>());
            };
            var configuration = new List<string>();
            foreach (var task in workspace.Tasks)
            {
                string tag = Catalog.GetSetting("archive_task_tag:" + task.Id);
                if (!string.IsNullOrEmpty(tag))
                    selection.TaskTags[tag] = task.Id;
            }
            foreach (var task in workspace.Tasks.Where(item => !item.Deleted && (taskIds == null || taskIds.Contains(item.Id))))
            {
                var roots = validRoots(task.TargetIds);
                var sources = workspace.Sources.Where(source => !source.Deleted && task.SourceIds.Contains(source.Id)).Select(source => source.Location).ToList();
                configuration.Add(task.Id + "\0" + string.Join("\0", roots) + "\0" + string.Join("\0", sources) + "\0" + task.Selection.Identity());
                addTargets(task.Id, roots);
                if (roots.Count == 0)
                    continue;
                var files = Catalog.GetTaskArchiveFiles(task.Id).ToLookup(file => file.ArchiveId);
                foreach (var archive in archives[task.Id])
                    if (!files.Contains(archive.ArchiveId) || files[archive.ArchiveId].Any(file =>
                    {
                        string path = SourcePath(file);
                        // Older imported metadata can lack a resolvable original source.
                        // Keep its registered manifest in scope until the source is known.
                        return string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) ||
                            sources.Any(root => Under(path, root)) && task.Selection.Includes(path);
                    }))
                        addArchive(archive.ArchiveId, task.Id);
            }

            if (taskIds == null || taskIds.Contains("__catalog__"))
            {
                var roots = validRoots(DatabaseBackupTargets());
                addTargets("__catalog__", roots);
                configuration.Add("__catalog__\0" + string.Join("\0", roots));
                foreach (var archive in archives["__catalog__"])
                    addArchive(archive.ArchiveId, "__catalog__");
            }

            foreach (var node in Catalog.NodeRevisions().Concat(Catalog.GetNodes()))
                if (selection.TaskRoots.ContainsKey(node.TaskId))
                    addArchive(node.ArchiveId, node.TaskId);
            selection.Configuration = string.Join("\n", configuration.OrderBy(item => item, StringComparer.Ordinal));
            return selection;
        }
    }
}
