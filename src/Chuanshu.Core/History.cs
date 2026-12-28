using Microsoft.Data.Sqlite;
namespace Chuanshu;

sealed class History : IDisposable
{
    readonly SqliteConnection db;
    readonly int limit;
    readonly object gate = new();
    long version;
    public long Version => Interlocked.Read(ref version);
    public History(Settings settings, bool persist)
    {
        var path = persist ? settings.Database : ":memory:";
        if (persist) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        limit = settings.Number("history", "max_rows", 50000);
        if (persist)
        {
            try
            {
                using var pragma = db.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
                pragma.ExecuteNonQuery();
            }
            catch { }
        }
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY AUTOINCREMENT,proto TEXT NOT NULL,peer_key TEXT NOT NULL,peer_name TEXT,direction TEXT NOT NULL,kind TEXT NOT NULL,content TEXT,file_name TEXT,file_path TEXT,file_size INTEGER DEFAULT 0,ts REAL NOT NULL);
            CREATE INDEX IF NOT EXISTS idx_msg_peer ON messages(proto,peer_key,id);
            CREATE TABLE IF NOT EXISTS peers(proto TEXT NOT NULL,peer_key TEXT NOT NULL,name TEXT,host TEXT,platform TEXT,ip TEXT,port INTEGER,last_ts REAL,PRIMARY KEY(proto,peer_key));
            CREATE TABLE IF NOT EXISTS peer_instances(proto TEXT NOT NULL,peer_key TEXT NOT NULL,ip TEXT NOT NULL,app_id TEXT NOT NULL,PRIMARY KEY(proto,peer_key));
            """;
        cmd.ExecuteNonQuery();
    }
    public void Add(Entry e)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO messages(proto,peer_key,peer_name,direction,kind,content,file_name,file_path,file_size,ts)
                VALUES($v,$k,$n,$dir,$kind,$body,$file,$path,$size,$time);
                INSERT OR REPLACE INTO peers VALUES($v,$k,$n,$host,$platform,$ip,$port,$time);
                """;
            if (e.Peer.AppId.Length > 0)
            {
                cmd.CommandText += "INSERT OR REPLACE INTO peer_instances VALUES($v,$k,$ip,$app);";
                cmd.Parameters.AddWithValue("$app", e.Peer.AppId);
            }
            else
                cmd.CommandText += "DELETE FROM peer_instances WHERE proto=$v AND peer_key=$k AND ip<>$ip;";
            if (limit > 0) cmd.CommandText += "DELETE FROM messages WHERE id <= (SELECT id FROM messages ORDER BY id DESC LIMIT 1 OFFSET $limit);";
            foreach (var (key, value) in new (string, object)[] { ("v", e.Peer.Proto), ("k", e.Peer.Key), ("n", e.Peer.Name), ("dir", e.Direction), ("kind", e.Kind), ("body", e.Body), ("file", Path.GetFileName(e.Path)), ("path", e.Path), ("size", e.Size), ("time", e.Time), ("host", e.Peer.Host), ("platform", e.Peer.Platform), ("ip", e.Peer.Ip), ("port", e.Peer.Port), ("limit", limit) })
                cmd.Parameters.AddWithValue("$" + key, value);
            cmd.ExecuteNonQuery();
            tx.Commit();
            Interlocked.Increment(ref version);
        }
    }
    public List<Peer> Contacts()
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT p.proto,p.peer_key,coalesce(p.name,p.peer_key),coalesce(p.ip,''),coalesce(p.port,0),
                       coalesce(p.platform,''),coalesce(p.host,''),coalesce(i.app_id,'')
                FROM peers p LEFT JOIN peer_instances i ON p.proto=i.proto AND p.peer_key=i.peer_key AND p.ip=i.ip
                """;
            using var r = cmd.ExecuteReader();
            var result = new List<Peer>();
            while (r.Read()) result.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetString(6), AppId: r.GetString(7)));
            return result;
        }
    }
    public List<Entry> Read(int count, string filter = "", Peer[]? members = null)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            var where = "WHERE (instr(coalesce(peer_name,''),$q) OR instr(coalesce(content,''),$q) OR instr(coalesce(file_name,''),$q) OR $q='')";
            if (members != null)
            {
                var clauses = new List<string>();
                foreach (var p in members.DistinctBy(p => (p.Proto, p.Key)))
                {
                    var i = clauses.Count;
                    clauses.Add($"(proto=$v{i} AND peer_key=$k{i})");
                    cmd.Parameters.AddWithValue($"$v{i}", p.Proto);
                    cmd.Parameters.AddWithValue($"$k{i}", p.Key);
                }
                where += clauses.Count == 0 ? " AND 0" : " AND (" + string.Join(" OR ", clauses) + ")";
            }
            cmd.CommandText = $"SELECT proto,peer_key,coalesce(peer_name,peer_key),direction,kind,coalesce(content,''),coalesce(nullif(file_path,''),file_name,''),coalesce(file_size,0),ts,id FROM messages {where} ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$q", filter);
            cmd.Parameters.AddWithValue("$n", count);
            using var r = cmd.ExecuteReader();
            var result = new List<Entry>();
            while (r.Read()) result.Add(new(new(r.GetString(0), r.GetString(1), r.GetString(2), "", 0), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetInt64(7), r.GetDouble(8), r.GetInt64(9)));
            return result;
        }
    }
    public void Delete(IEnumerable<long> ids)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM messages WHERE id=$id";
            var parameter = cmd.Parameters.AddWithValue("$id", 0L);
            foreach (long id in ids)
            {
                parameter.Value = id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            Interlocked.Increment(ref version);
        }
    }

    public void Clear(Peer[]? members = null)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            if (members == null)
            {
                cmd.CommandText = "DELETE FROM messages";
                cmd.ExecuteNonQuery();
            }
            else
            {
                cmd.CommandText = "DELETE FROM messages WHERE proto=$proto AND peer_key=$key";
                var proto = cmd.Parameters.AddWithValue("$proto", "");
                var key = cmd.Parameters.AddWithValue("$key", "");
                foreach (var peer in members.DistinctBy(p => (p.Proto, p.Key)))
                {
                    proto.Value = peer.Proto;
                    key.Value = peer.Key;
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
            Interlocked.Increment(ref version);
        }
    }

    public void Dispose() => db.Dispose();
}
