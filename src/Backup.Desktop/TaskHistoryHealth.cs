using System;
using System.Collections.Generic;
using System.Linq;
using Backup.Core;

namespace Backup.Desktop
{
    internal sealed class TaskHistoryHealth
    {
        private sealed class ArchiveHealth
        {
            internal string Recorded = "complete";
            internal string Selected, SelectedWithPolicy, State;
            internal bool ExcludedProblem, UseSelectedWithPeers;
            internal HashSet<string> FailedEmptyTargets;
        }

        private readonly ISet<string> filter;
        private readonly Dictionary<long, ArchiveHealth> archives = new Dictionary<long, ArchiveHealth>();

        internal TaskHistoryHealth(IEnumerable<FileHistoryRow> rows, ISet<string> repositories, ISet<string> filter,
            AllBackupCheckResult review)
        {
            this.filter = filter;
            var scope = filter ?? repositories;
            foreach (var row in rows)
            {
                ArchiveHealth archive;
                if (!archives.TryGetValue(row.ArchiveId, out archive))
                {
                    archives.Add(row.ArchiveId, archive = new ArchiveHealth());
                    // An unsuccessful target may be recorded with zero stored
                    // bytes. Use it for health without offering it as a copy.
                    if (scope != null && row.ArchivePlacements != null)
                        foreach (var placement in row.ArchivePlacements)
                            if (placement.StoredBytes == 0 && !placement.GroupId.StartsWith("transfer:", StringComparison.Ordinal) &&
                                (HistoryStatus.NeedsRepair(placement.Status) || placement.Status == "detached" && !scope.Contains(placement.DestinationId)))
                            {
                                if (scope.Contains(placement.DestinationId))
                                {
                                    if (archive.FailedEmptyTargets == null)
                                        archive.FailedEmptyTargets = new HashSet<string>(StringComparer.Ordinal);
                                    archive.FailedEmptyTargets.Add(placement.DestinationId);
                                }
                                else
                                    archive.ExcludedProblem = true;
                            }
                }

                string recorded = HistoryStatus.Code(row, true);
                archive.Recorded = HistoryStatus.Worse(archive.Recorded, recorded);
                if (scope != null && scope.Contains(row.DestinationId))
                {
                    archive.Selected = HistoryStatus.Worse(archive.Selected ?? "complete", HistoryStatus.Code(row, false));
                    archive.SelectedWithPolicy = HistoryStatus.Worse(archive.SelectedWithPolicy ?? "complete", recorded);
                }
                else if (!string.IsNullOrEmpty(row.DestinationId) && HistoryStatus.NeedsRepair(row.PlacementStatus))
                    archive.ExcludedProblem = true;
            }

            foreach (var pair in archives)
            {
                var archive = pair.Value;
                bool reviewed = review != null && review.Selection.Includes(pair.Key) && !review.ObsoleteIds.Contains(pair.Key);
                // Archive-wide flags can describe copies on a former target. The
                // current check supplies policy issues that have no placement yet.
                bool useSelected = filter != null || reviewed || archive.ExcludedProblem && archive.FailedEmptyTargets == null;
                archive.State = archive.Selected == null ? archive.Recorded : useSelected ? archive.Selected : archive.SelectedWithPolicy;
                archive.UseSelectedWithPeers = !useSelected && archive.Selected != null && archive.ExcludedProblem;
            }

            if (review == null)
                return;
            foreach (var finding in review.Findings)
            {
                ArchiveHealth archive;
                if (!archives.TryGetValue(finding.ArchiveId, out archive) || !review.Selection.Includes(finding.ArchiveId) ||
                    review.ObsoleteIds.Contains(finding.ArchiveId) ||
                    !string.IsNullOrEmpty(finding.Destination) && scope != null && !scope.Contains(finding.Destination) ||
                    filter != null && finding.ArchiveLevel && finding.Status == "redundancy-shortfall")
                    continue;
                string issue = FindingState(finding);
                if (issue != null)
                    archive.State = HistoryStatus.Worse(archive.State, issue);
            }
        }

        internal string File(IList<FileHistoryRow> copies)
        {
            string state = null;
            foreach (var row in copies)
                if (filter == null || filter.Contains(row.DestinationId))
                {
                    var archive = archives[row.ArchiveId];
                    // A supplemental archive can already hold this file on a
                    // target where the original archive never stored a copy.
                    bool coveredByPeers = archive.UseSelectedWithPeers && archive.FailedEmptyTargets.All(destination => copies.Any(copy =>
                        copy.ArchiveId != row.ArchiveId && copy.DestinationId == destination && HistoryStatus.Code(copy, false) == "complete"));
                    state = HistoryStatus.Worse(state ?? "complete", coveredByPeers ? archive.Selected : archive.State);
                }
            return state ?? "unknown";
        }

        private static string FindingState(IntegrityFinding finding)
        {
            string state = finding.Status ?? "";
            if (state.StartsWith("unavailable", StringComparison.Ordinal))
                return state;
            if (state == "confirmation-pending" || state == "reconcile-required")
                return "reconcile-required";
            if (!finding.RequiresManualRepairConfirmation)
                return null;
            switch (state)
            {
                case "manifest-incomplete":
                    return "damaged";
                case "unregistered-copy":
                case "present-size-matched":
                    return "registration-mismatch";
                case "missing":
                case "size-or-name-mismatch":
                case "content-damaged":
                case "damaged":
                case "interrupted":
                case "redundancy-shortfall":
                    return state;
                default:
                    return "repair-required";
            }
        }
    }
}
