using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Backup.Core
{
    public sealed partial class BackupCatalog
    {
        // A detached copy has independent ownership: migration/GC cannot delete a kept object.
        private void DetachWarehouseUnsafe(string groupId, string mode)
        {
            bool single = groupId.StartsWith("single:");
            string destination = single ? LoadTopology().Groups.Single(g => g.Id == groupId).DestinationIds.Single() : "";
            if (single && mode == "keep")
            {
                DetachRemovedRepository(destination);
                return;
            }
            var places = database.Query("SELECT archive_id,group_id,destination_id FROM placements WHERE (?=1 AND destination_id=?) OR (?=0 AND group_id=?)", single ? 1 : 0, destination, single ? 1 : 0, groupId);
            var ids = places.Select(r => (long)r[0]).Distinct().ToList();
            foreach (long id in ids)
                if (HasOutstandingTransfer(id) || GetReplicaStages(id).Count > 0 || Scalar("SELECT count(*) FROM archive_leases WHERE archive_id=?", id) > 0 ||
                    GetArchive(id).Status == "writing")
                    throw new IOException("备份包正在读取、上传或等待核对，请处理完成后再删除仓库。");
            foreach (var place in places)
            {
                long id = (long)place[0];
                string group = (string)place[1], physical = (string)place[2];
                database.Execute(
                    ("INSERT OR IGNORE INTO warehouse_detached(name,destination_id,group_id,archive_id,mode,state) SELECT c.name,c.destination_id,c.group_id,o.archive_id,?,'pending' " +
                    "FROM object_copies c JOIN objects o ON o.name=c.name WHERE o.archive_id=? AND c.group_id=? AND c.destination_id=? AND c.state<>'deleted'"),
                    mode,
                    id,
                    group,
                    physical
                );
                database.Execute("DELETE FROM object_copies WHERE group_id=? AND destination_id=? AND name IN(SELECT name FROM objects WHERE archive_id=?)", group, physical, id);
                database.Execute("UPDATE placements SET status='detached',stored=0,reserved=0 WHERE archive_id=? AND group_id=? AND destination_id=?", id, group, physical);
                database.Execute("UPDATE archives SET status='repair-required' WHERE id=? AND status<>'cleaned'", id);
            }

            if (single)
            {
                database.Execute(
                    ("INSERT OR IGNORE INTO warehouse_detached(name,destination_id,group_id,archive_id,mode,state) SELECT " +
                    "name,destination_id,?,archive_id,?,'pending' FROM retired_objects WHERE destination_id=?"),
                    groupId,
                    mode,
                    destination
                );
                database.Execute("DELETE FROM retired_objects WHERE destination_id=?", destination);
            }
        }

        private void DetachRemovedRepository(string destination)
        {
            // Explicitly removing a physical repository leaves its files alone.
            // A failed upload can leave a reservation without any active writer.
            if (Scalar("SELECT EXISTS(SELECT 1 FROM placements p JOIN archives a ON a.id=p.archive_id WHERE p.destination_id=? AND " +
                "(a.status='writing' OR p.status IN ('writing','reconcile-required') OR EXISTS(SELECT 1 FROM archive_leases l WHERE l.archive_id=p.archive_id))) " +
                "OR EXISTS(SELECT 1 FROM replica_stages WHERE destination_id=?) " +
                "OR EXISTS(SELECT 1 FROM volume_transfers WHERE destination_id=? AND state<>'failed-upload' AND state NOT LIKE 'damaged-%') " +
                "OR EXISTS(SELECT 1 FROM openlist_upload_tasks WHERE destination_id=? AND state NOT IN ('failed','canceled','not-found'))",
                destination, destination, destination, destination) != 0)
                throw new IOException("仓库仍有正在读取、上传或等待核对的备份，请处理完成后再移除。");

            database.Execute("INSERT OR IGNORE INTO warehouse_detached(name,destination_id,group_id,archive_id,mode,state) " +
                "SELECT c.name,c.destination_id,c.group_id,o.archive_id,'keep','pending' FROM object_copies c JOIN objects o ON o.name=c.name " +
                "WHERE c.destination_id=? AND c.state<>'deleted'", destination);
            database.Execute("INSERT OR IGNORE INTO warehouse_detached(name,destination_id,group_id,archive_id,mode,state) " +
                "SELECT name,destination_id,group_id,archive_id,'keep','pending' FROM retired_objects WHERE destination_id=?", destination);
            database.Execute("UPDATE archives SET status='repair-required' WHERE status IN ('complete','redundancy-shortfall') AND " +
                "id IN (SELECT archive_id FROM placements WHERE destination_id=? AND (stored>0 OR reserved>0))", destination);
            database.Execute("UPDATE placements SET status='detached',stored=0,reserved=0,error='' " +
                "WHERE destination_id=? AND status NOT IN ('cleaned','detached')", destination);
            database.Execute("DELETE FROM object_copies WHERE destination_id=?", destination);
            database.Execute("DELETE FROM retired_objects WHERE destination_id=?", destination);
            database.Execute("DELETE FROM volume_transfers WHERE destination_id=?", destination);
            database.Execute("DELETE FROM upload_temporaries WHERE destination_id=?", destination);
            RepositoryStatusChanged(CatalogChange.Archives | CatalogChange.Topology);
            RepositoryDestinationsChanged(new[] { destination });
        }

        public bool ClearRemovedWarehouseReferences()
        {
            return Transaction(delegate
            {
                int before = database.ChangeStamp;
                var removed = database.Query("SELECT r.id FROM resource_retirements r WHERE r.kind='destination' AND r.mode='keep' AND r.state='complete' " +
                    "AND EXISTS(SELECT 1 FROM warehouse_detached d WHERE d.destination_id=r.id AND d.mode='keep')");
                foreach (var row in removed)
                {
                    string destination = (string)row[0];
                    database.Execute("UPDATE destinations SET used_bytes=MAX(0,used_bytes-(SELECT COALESCE(SUM(o.size),0) FROM warehouse_detached d " +
                        "JOIN objects o ON o.name=d.name WHERE d.destination_id=? AND d.mode='keep' AND d.state='pending')) WHERE id=?",
                        destination, destination);
                    database.Execute("DELETE FROM object_locations WHERE destination_id=? AND name IN " +
                        "(SELECT name FROM warehouse_detached WHERE destination_id=? AND mode='keep')", destination, destination);
                    database.Execute("DELETE FROM warehouse_detached WHERE destination_id=? AND mode='keep'", destination);
                }
                database.Execute("DELETE FROM warehouse_detached WHERE state='deleted' AND destination_id IN " +
                    "(SELECT id FROM resource_retirements WHERE kind='destination' AND mode IN ('keep','delete') AND state='complete')");

                if (database.ChangeStamp == before)
                    return false;
                database.Execute("UPDATE recovery_revision SET value=value+1 WHERE id=1");
                RepositoryStatusChanged(CatalogChange.Archives | CatalogChange.Topology);
                return true;
            });
        }

        public IList<RetiredObject> GetDetachedObjects(bool pendingDeletionOnly = true)
        {
            lock (gate)
                return database.Query(
                    ("SELECT d.archive_id,d.destination_id,o.name,o.size,o.sha256,d.group_id FROM warehouse_detached d JOIN objects o ON " +
                    "o.name=d.name WHERE (?=0 OR d.mode='delete') AND d.state='pending' AND (d.mode<>'keep' OR NOT EXISTS(" +
                    "SELECT 1 FROM resource_retirements r WHERE r.kind='destination' AND r.id=d.destination_id AND r.mode='keep' AND r.state='complete'))"),
                    pendingDeletionOnly ? 1 : 0
                )
                    .Select(r => new RetiredObject {
                    ArchiveId = (long)r[0],
                    DestinationId = (string)r[1],
                    GroupId = (string)r[5],
                    Object = new ObjectRecord {
                    Name = (string)r[2],
                    Size = (long)r[3],
                    Sha256 = (string)r[4]
                }
                })
                    .ToList();
        }

        public void DetachedObjectDeleted(string name, string destination)
        {
            Transaction(delegate
            {
                if (Scalar("SELECT count(*) FROM warehouse_detached WHERE name=? AND destination_id=? AND mode='delete' AND state='pending'", name, destination) == 0)
                    return 0;
                database.Execute("UPDATE destinations SET used_bytes=used_bytes-(SELECT size FROM objects WHERE name=?) WHERE id=?", name, destination);
                database.Execute("UPDATE warehouse_detached SET state='deleted',error='' WHERE name=? AND destination_id=?", name, destination);
                var item = database.Query("SELECT size,archive_id FROM objects WHERE name=?", name);
                if (item.Count > 0)
                    RepositoryObjectCommitted(destination, name, (long)item[0][0], (long)item[0][1], false);
                return 0;
            });
        }

        public void DetachedObjectError(string name, string destination, string error)
        {
            lock (gate)
                database.Execute("UPDATE warehouse_detached SET error=? WHERE name=? AND destination_id=?", error, name, destination);
        }

        public IList<FileHistoryRow> GetArchivedFiles(long id)
        {
            lock (gate)
                return database.Query(("SELECT a.id,a.task_id,f.path,f.source_path,f.size,f.modified,a.name,f.state,a.status,f.entry_path FROM archive_files f " +
                    "JOIN archives a ON a.id=f.archive_id WHERE a.id=?"), id)
                    .Select(r => new FileHistoryRow {
                    ArchiveId = (long)r[0],
                    TaskId = (string)r[1],
                    Path = (string)r[2],
                    SourcePath = (string)r[3],
                    Size = (long)r[4],
                    Modified = (long)r[5],
                    ArchiveName = (string)r[6],
                    FileState = (string)r[7],
                    ArchiveStatus = (string)r[8],
                    EntryPath = (string)r[9]
                })
                    .ToList();
        }
    }
}
