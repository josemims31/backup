using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Backup.Core
{
    public sealed partial class BackupCatalog
    {
        private long warehouseFileSequence;
        public long WarehouseFileSequence
        {
            get { return System.Threading.Interlocked.Read(ref warehouseFileSequence); }
        }

        private void InitializeWarehouseCapacity()
        {
            database.Execute("CREATE TABLE IF NOT EXISTS warehouse_usage(destination_id TEXT PRIMARY KEY REFERENCES destinations(id) ON DELETE CASCADE, " +
                "protocol TEXT NOT NULL,location TEXT NOT NULL,ignore_case INTEGER NOT NULL,used_bytes INTEGER NOT NULL DEFAULT 0)");
            database.Execute("CREATE TABLE IF NOT EXISTS warehouse_usage_files(destination_id TEXT NOT NULL REFERENCES warehouse_usage(destination_id) ON DELETE CASCADE, " +
                "folder TEXT NOT NULL,name TEXT NOT NULL,size INTEGER NOT NULL CHECK(size>=0),PRIMARY KEY(destination_id,folder,name))");
            database.Execute("CREATE INDEX IF NOT EXISTS warehouse_usage_files_name ON warehouse_usage_files(destination_id,name)");
            database.Execute("CREATE TRIGGER IF NOT EXISTS warehouse_usage_file_added AFTER INSERT ON warehouse_usage_files BEGIN " +
                "UPDATE warehouse_usage SET used_bytes=used_bytes+NEW.size WHERE destination_id=NEW.destination_id; END");
            database.Execute("CREATE TRIGGER IF NOT EXISTS warehouse_usage_file_removed AFTER DELETE ON warehouse_usage_files BEGIN " +
                "UPDATE warehouse_usage SET used_bytes=used_bytes-OLD.size WHERE destination_id=OLD.destination_id; END");
            database.Execute("CREATE TRIGGER IF NOT EXISTS warehouse_usage_file_resized AFTER UPDATE OF size ON warehouse_usage_files BEGIN " +
                "UPDATE warehouse_usage SET used_bytes=used_bytes+NEW.size-OLD.size WHERE destination_id=NEW.destination_id; END");
            database.Execute("CREATE VIEW IF NOT EXISTS current_warehouse_usage AS SELECT u.* FROM warehouse_usage u JOIN destinations d ON " +
                "d.id=u.destination_id AND d.protocol=u.protocol AND d.location=u.location");
            // Repair can reuse only the bytes already charged to the target. A
            // copy absent from a complete listing supplies no capacity credit.
            database.Execute("CREATE VIEW IF NOT EXISTS warehouse_copy_capacity AS SELECT c.destination_id,c.group_id,o.archive_id,o.size AS registered_bytes," +
                "CASE WHEN u.destination_id IS NULL THEN o.size ELSE COALESCE((SELECT MIN(o.size,MAX(f.size)) FROM warehouse_usage_files f " +
                "WHERE f.destination_id=c.destination_id AND f.name=CASE u.ignore_case WHEN 1 THEN UPPER(c.name) ELSE c.name END),0) END AS occupied_bytes " +
                "FROM object_copies c JOIN objects o ON o.name=c.name LEFT JOIN current_warehouse_usage u ON u.destination_id=c.destination_id WHERE c.state<>'deleted'");
        }

        public void RecordInspectedWarehouseUsage(IList<DestinationDefinition> destinations, IList<RepositoryObjectResult> files, long fileSequence)
        {
            if (destinations.Count == 0)
                return;
            var byRepository = files.ToLookup(file => file.DestinationId);
            Transaction(delegate
            {
                if (WarehouseFileSequence != fileSequence)
                    return 0;
                int before = database.ChangeStamp;
                foreach (var destination in destinations)
                {
                    if (Scalar("SELECT count(*) FROM destinations WHERE id=? AND protocol=? AND location=?", destination.Id, destination.Protocol, destination.Location) == 0)
                        continue;
                    bool local = RepositoryModules.IsFileSystem(destination.Protocol);
                    var entries = byRepository[destination.Id].GroupBy(file => file.Folder)
                        .SelectMany(folder =>
                        {
                            string key = CapacityKey(ObjectStoragePath.Relative(destination, folder.Key), local);
                            return folder.Select(file => new { Folder = key, Name = CapacityKey(file.Name, local), file.Size });
                        }).GroupBy(file => Tuple.Create(file.Folder, file.Name)).ToDictionary(group => group.Key, group => group.Sum(file => file.Size));
                    if (Scalar("SELECT count(*) FROM current_warehouse_usage WHERE destination_id=?", destination.Id) == 0)
                    {
                        database.Execute("DELETE FROM warehouse_usage WHERE destination_id=?", destination.Id);
                        database.Execute("INSERT INTO warehouse_usage(destination_id,protocol,location,ignore_case) VALUES(?,?,?,?)",
                            destination.Id, destination.Protocol, destination.Location, local);
                    }
                    var previous = database.Query("SELECT folder,name,size FROM warehouse_usage_files WHERE destination_id=?", destination.Id)
                        .ToDictionary(row => Tuple.Create((string)row[0], (string)row[1]), row => (long)row[2]);
                    database.ExecuteMany("DELETE FROM warehouse_usage_files WHERE destination_id=? AND folder=? AND name=?",
                        previous.Keys.Where(key => !entries.ContainsKey(key)).Select(key => new object[] { destination.Id, key.Item1, key.Item2 }));
                    database.ExecuteMany("INSERT INTO warehouse_usage_files(destination_id,folder,name,size) VALUES(?,?,?,?)",
                        entries.Where(file => !previous.ContainsKey(file.Key)).Select(file => new object[] { destination.Id, file.Key.Item1, file.Key.Item2, file.Value }));
                    database.ExecuteMany("UPDATE warehouse_usage_files SET size=? WHERE destination_id=? AND folder=? AND name=?",
                        entries.Where(file => previous.ContainsKey(file.Key) && previous[file.Key] != file.Value)
                            .Select(file => new object[] { file.Value, destination.Id, file.Key.Item1, file.Key.Item2 }));
                }
                if (database.ChangeStamp != before)
                {
                    RepositoryStatusChanged(CatalogChange.Archives);
                    RepositoryDestinationsChanged(destinations.Select(destination => destination.Id));
                }
                return 0;
            });
        }

        private static string CapacityKey(string value, bool local)
        {
            return local ? value.ToUpperInvariant() : value;
        }

        public void ObserveWarehouseFileChanges(IList<RepositoryObjectResult> results)
        {
            Transaction(delegate
            {
                foreach (var result in results)
                    ApplyWarehouseFileChange(result);
                RepositoryStatusChanged(CatalogChange.Archives);
                RepositoryDestinationsChanged(results.Select(result => result.DestinationId));
                return 0;
            });
        }

        private void ApplyWarehouseFileChange(RepositoryObjectResult result)
        {
            if (result.Exists && (result.Directory || result.Size < 0))
                return;
            System.Threading.Interlocked.Increment(ref warehouseFileSequence);
            var rows = database.Query("SELECT protocol,location,ignore_case FROM current_warehouse_usage WHERE destination_id=?", result.DestinationId);
            if (rows.Count == 0)
                return;
            var definition = new DestinationDefinition { Id = result.DestinationId, Protocol = (string)rows[0][0], Location = (string)rows[0][1] };
            bool local = (long)rows[0][2] != 0;
            string folder;
            try
            {
                folder = CapacityKey(ObjectStoragePath.Relative(definition, result.Folder), local);
            }
            catch (IOException)
            {
                // Migration can report a file on a different root before it is published.
                return;
            }
            string name = CapacityKey(result.Name, local);
            if (result.Directory)
            {
                string subtree = ObjectStoragePath.Join(folder, name), prefix = subtree + "/";
                database.Execute("DELETE FROM warehouse_usage_files WHERE destination_id=? AND (folder=? OR substr(folder,1,?)=?)",
                    result.DestinationId, subtree, prefix.Length, prefix);
            }
            else if (result.Exists)
            {
                database.Execute("INSERT OR IGNORE INTO warehouse_usage_files(destination_id,folder,name,size) VALUES(?,?,?,?)",
                    result.DestinationId, folder, name, result.Size);
                database.Execute("UPDATE warehouse_usage_files SET size=? WHERE destination_id=? AND folder=? AND name=? AND size<>?",
                    result.Size, result.DestinationId, folder, name, result.Size);
            }
            else
                database.Execute("DELETE FROM warehouse_usage_files WHERE destination_id=? AND folder=? AND name=?", result.DestinationId, folder, name);
        }

        internal IDictionary<string, long> ArchiveCapacityCredits(long id)
        {
            lock (gate)
                return database.Query("SELECT destination_id,SUM(occupied_bytes) FROM warehouse_copy_capacity WHERE archive_id=? GROUP BY destination_id", id)
                    .ToDictionary(row => (string)row[0], row => (long)row[1]);
        }

        internal long ReplicaCapacityGap(ReplicaStage stage)
        {
            lock (gate)
                return Scalar("SELECT COALESCE(SUM(registered_bytes-occupied_bytes),0) FROM warehouse_copy_capacity " +
                    "WHERE archive_id=? AND destination_id=? AND group_id<>?", stage.ArchiveId, stage.DestinationId, stage.ShadowGroupId);
        }
    }
}
