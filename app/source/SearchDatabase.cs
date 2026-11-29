using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Iris {
    internal sealed class SearchDatabaseException : Exception {
        internal SearchDatabaseException(string message):base(message){}
    }
    internal sealed class SearchDatabase {
        const string Columns="path,name,length,modified,image";
        readonly string path;
        volatile bool ready, trigram;

        internal SearchDatabase(string directory) { path=Path.Combine(directory,"index.sqlite"); }
        internal bool Ready { get { return ready; } }

        internal bool Initialize(CancellationToken token, bool enableTrigram=true) {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using(var db=Open(token)) {
                db.Exec("PRAGMA journal_mode=WAL;"+
                    "CREATE TABLE IF NOT EXISTS files(id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE,path TEXT NOT NULL,name TEXT NOT NULL,"+
                    "length INTEGER NOT NULL,modified INTEGER NOT NULL,image INTEGER NOT NULL,vector BLOB,rejected INTEGER NOT NULL DEFAULT 0,seen INTEGER NOT NULL DEFAULT 0);"+
                    "CREATE INDEX IF NOT EXISTS by_name ON files(name);"+
                    "CREATE INDEX IF NOT EXISTS by_image ON files(id) WHERE vector IS NOT NULL;"+
                    "CREATE INDEX IF NOT EXISTS pending_images ON files(id) WHERE image=1 AND vector IS NULL AND rejected=0;"+
                    "CREATE TABLE IF NOT EXISTS counts(entries INTEGER NOT NULL,images INTEGER NOT NULL,migrated INTEGER NOT NULL);"+
                    "INSERT INTO counts SELECT 0,0,0 WHERE NOT EXISTS(SELECT 1 FROM counts);"+
                    "CREATE TRIGGER IF NOT EXISTS count_add AFTER INSERT ON files BEGIN UPDATE counts SET entries=entries+1,images=images+(new.vector IS NOT NULL); END;"+
                    "CREATE TRIGGER IF NOT EXISTS count_del AFTER DELETE ON files BEGIN UPDATE counts SET entries=entries-1,images=images-(old.vector IS NOT NULL); END;"+
                    "CREATE TRIGGER IF NOT EXISTS count_vec AFTER UPDATE OF vector ON files WHEN (old.vector IS NULL)<>(new.vector IS NULL) BEGIN UPDATE counts SET images=images+(new.vector IS NOT NULL)-(old.vector IS NOT NULL); END;");
                if(enableTrigram) {
                    try { db.Exec("CREATE VIRTUAL TABLE temp.probe USING fts5(name,tokenize='trigram case_sensitive 1')"); trigram=true; }
                    catch(SearchDatabaseException) { token.ThrowIfCancellationRequested(); trigram=false; }
                }
                if(trigram) {
                    using(var exists=db.Prepare("SELECT 1 FROM sqlite_master WHERE name='names_add'")) {
                        if(!exists.Row()) db.Transaction(()=>{
                            db.Exec("CREATE VIRTUAL TABLE IF NOT EXISTS names USING fts5(name,content='files',content_rowid='id',tokenize='trigram case_sensitive 1');"+
                                "CREATE TRIGGER names_add AFTER INSERT ON files BEGIN INSERT INTO names(rowid,name) VALUES(new.id,new.name); END;"+
                                "CREATE TRIGGER names_del AFTER DELETE ON files BEGIN INSERT INTO names(names,rowid,name) VALUES('delete',old.id,old.name); END;"+
                                "CREATE TRIGGER names_edit AFTER UPDATE OF name ON files WHEN old.name<>new.name BEGIN "+
                                "INSERT INTO names(names,rowid,name) VALUES('delete',old.id,old.name); INSERT INTO names(rowid,name) VALUES(new.id,new.name); END;"+
                                "INSERT INTO names(names) VALUES('rebuild')");
                        });
                    }
                } else db.Exec("DROP TRIGGER IF EXISTS names_add; DROP TRIGGER IF EXISTS names_del; DROP TRIGGER IF EXISTS names_edit");
                ready=true;
                using(var statement=db.Prepare("SELECT migrated FROM counts"))return statement.Row()&&statement.Number(0)==0;
            }
        }

        internal void CompleteMigration(CancellationToken token) { using(var db=Open(token)) db.Exec("UPDATE counts SET migrated=1"); }

        internal int[] Counts(CancellationToken token) {
            using(var db=Open(token,true))using(var row=db.Prepare("SELECT entries,images FROM counts")) {
                return row.Row()?new[]{(int)row.Number(0),(int)row.Number(1)}:new int[2];
            }
        }

        internal void Import(List<SearchFile> files,CancellationToken token) {
            if(files.Count==0)return;
            using(var db=Open(token))using(var insert=db.Prepare("INSERT OR IGNORE INTO files(key,path,name,length,modified,image,seen,vector) VALUES(?1,?2,?3,?4,?5,?6,?7,?8)")) {
                db.Transaction(()=>{
                    foreach(var file in files){
                        token.ThrowIfCancellationRequested();BindFile(insert,file,0);insert.Blob(8,file.Vector);insert.Done();insert.Reset();
                    }
                });
            }
        }

        static string Key(string value) { return value.ToUpperInvariant(); }
        static string EndOfRange(string prefix) { return prefix+"\U0010ffff"; }
        static string RootCondition(List<string> args,string[] roots) {
            var ranges=new List<string>();
            foreach(string root in roots) {
                string key=Key(root);
                args.Add(key); args.Add(EndOfRange(key));
                ranges.Add("(files.key>=?"+(args.Count-1)+" AND files.key<?"+args.Count+")");
            }
            return ranges.Count==0?"0":"("+string.Join(" OR ",ranges)+")";
        }

        internal void Store(List<SearchFile> files,long seen,CancellationToken token) {
            if(files.Count==0)return;
            using(var db=Open(token))using(var touch=db.Prepare("UPDATE files SET seen=?4 WHERE key=?1 AND path=?2 AND length=?3 AND modified=?5"))
            using(var update=db.Prepare("UPDATE files SET path=?2,name=?3,length=?4,modified=?5,image=?6,seen=?7,"+
                "vector=CASE WHEN length=?4 AND modified=?5 AND image=?6 THEN vector ELSE NULL END,"+
                "rejected=CASE WHEN length=?4 AND modified=?5 AND image=?6 THEN rejected ELSE 0 END WHERE key=?1"))
            using(var insert=db.Prepare("INSERT INTO files(key,path,name,length,modified,image,seen,vector) VALUES(?1,?2,?3,?4,?5,?6,?7,?8)")) {
                db.Transaction(()=>{
                    foreach(var file in files) {
                        token.ThrowIfCancellationRequested();
                        touch.Text(1,Key(file.Path));touch.Text(2,file.Path);touch.Integer(3,file.Length);touch.Integer(4,seen);touch.Integer(5,file.Modified);
                        touch.Done();bool unchanged=db.Changed;touch.Reset();
                        if(unchanged)continue;
                        if(file.FoldedName==null)file.FoldedName=SearchRanking.Fold(Path.GetFileName(file.Path));
                        BindFile(update,file,seen);update.Done();
                        if(!db.Changed) { BindFile(insert,file,seen);insert.Blob(8,file.Vector);insert.Done();insert.Reset(); }
                        update.Reset();
                    }
                });
            }
        }
        static void BindFile(Statement s,SearchFile f,long seen) {
            s.Text(1,Key(f.Path));s.Text(2,f.Path);s.Text(3,f.FoldedName);s.Integer(4,f.Length);s.Integer(5,f.Modified);
            s.Integer(6,f.Image?1:0);s.Integer(7,seen);
        }

        internal void Reconcile(string[] roots,long seen,CancellationToken token) {
            var args=new List<string>();string keep=RootCondition(args,roots);
            using(var db=Open(token))using(var remove=db.Prepare("DELETE FROM files WHERE NOT "+keep+" OR seen<>?"+(args.Count+1))) {
                remove.Texts(args);remove.Integer(args.Count+1,seen);remove.Done();
            }
        }
        internal void Remove(string file,CancellationToken token) {
            string key=Key(file),prefix=key.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            using(var db=Open(token))using(var remove=db.Prepare("DELETE FROM files WHERE key=?1 OR (key>=?2 AND key<?3)")) {
                remove.Text(1,key);remove.Text(2,prefix);remove.Text(3,EndOfRange(prefix));remove.Done();
            }
        }

        internal List<SearchHit> Names(string query,int limit,string[] roots,CancellationToken token) {
            var hits=new List<SearchHit>();
            string folded=SearchRanking.Fold(query.Trim());
            if(!ready||folded.Length==0||roots.Length==0||limit<=0)return hits;
            string[] words=folded.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
            using(var db=Open(token,true)) {
                var args=new List<string>{folded,EndOfRange(folded)};string allowed=RootCondition(args,roots);
                ReadHits(db,"SELECT "+Columns+" FROM files INDEXED BY by_name WHERE name>=?1 AND name<?2 AND "+allowed+" ORDER BY key LIMIT "+limit,args,3,hits);
                if(hits.Count==limit)return hits;
                args=new List<string>{folded};allowed=RootCondition(args,roots);
                string[] indexed=trigram?words.Where(word=>System.Globalization.StringInfo.ParseCombiningCharacters(word).Length>=3).ToArray():new string[0];
                string source="files";
                if(indexed.Length>0) {
                    args.Add(string.Join(" AND ",indexed.Select(word=>"\""+word.Replace("\"","\"\"")+"\"")));
                    source="(SELECT rowid AS candidate FROM names WHERE names MATCH ?"+args.Count+") CROSS JOIN files ON files.id=candidate";
                }
                var conditions=new List<string>();
                foreach(string word in words){args.Add(word);conditions.Add("instr(files.name,?"+args.Count+")>0");}
                string match=string.Join(" AND ",conditions);
                ReadHits(db,"SELECT files."+Columns.Replace(",",",files.")+" FROM "+source+" WHERE "+allowed+" AND substr(files.name,1,length(?1))<>?1 AND "+match+" ORDER BY files.key LIMIT "+(limit-hits.Count),args,2,hits);
            }
            return hits;
        }
        static void ReadHits(Connection db,string sql,List<string> args,double score,List<SearchHit> hits) {
            using(var row=db.Prepare(sql)){row.Texts(args);while(row.Row())hits.Add(new SearchHit{File=ReadFile(row),Score=score});}
        }
        static SearchFile ReadFile(Statement row) {
            return new SearchFile{Path=row.String(0),FoldedName=row.String(1),Length=row.Number(2),Modified=row.Number(3),Image=row.Number(4)!=0};
        }

        internal IEnumerable<SearchFile> Images(string[] roots,CancellationToken token) {
            var args=new List<string>();string allowed=RootCondition(args,roots);
            using(var db=Open(token,true))using(var row=db.Prepare("SELECT "+Columns+",vector FROM files WHERE vector IS NOT NULL AND "+allowed)) {
                row.Texts(args);var bytes=new byte[512*sizeof(float)];var vector=new float[512];
                while(row.Row()) {
                    if(!row.ReadBlob(5,bytes))continue;
                    Buffer.BlockCopy(bytes,0,vector,0,bytes.Length);
                    var file=ReadFile(row);file.Vector=vector;yield return file;file.Vector=null;
                }
            }
        }
        internal List<SearchFile> NextImages(string[] roots,CancellationToken token) {
            var args=new List<string>();string allowed=RootCondition(args,roots);var result=new List<SearchFile>();
            using(var db=Open(token,true))using(var rows=db.Prepare("SELECT "+Columns+" FROM files WHERE image=1 AND vector IS NULL AND rejected=0 AND "+allowed+" ORDER BY id LIMIT 32")) {
                rows.Texts(args);while(rows.Row())result.Add(ReadFile(rows));
            }
            return result;
        }
        internal void FinishImage(SearchFile image,float[] vector,CancellationToken token) {
            using(var db=Open(token))using(var row=db.Prepare("UPDATE files SET vector=?1,rejected=?2 WHERE key=?3 AND length=?4 AND modified=?5 AND image=1 AND vector IS NULL")) {
                row.Blob(1,vector);row.Integer(2,vector==null?1:0);row.Text(3,Key(image.Path));row.Integer(4,image.Length);row.Integer(5,image.Modified);row.Done();
            }
        }

        Connection Open(CancellationToken token,bool readOnly=false) { return new Connection(path,token,readOnly); }

        sealed class Connection : IDisposable {
            internal IntPtr Handle;
            readonly CancellationToken token;
            readonly Progress progress;
            internal Connection(string path,CancellationToken token,bool readOnly) {
                this.token=token;token.ThrowIfCancellationRequested();
                try {
                    Check(sqlite3_open_v2(Utf8(path),out Handle,readOnly?1:2|4,IntPtr.Zero));
                    Check(sqlite3_busy_timeout(Handle,2500));
                    progress=()=>token.IsCancellationRequested?1:0;
                    sqlite3_progress_handler(Handle,1000,progress,IntPtr.Zero);
                    Exec("PRAGMA cache_size=-4096; PRAGMA mmap_size=0; PRAGMA temp_store=FILE;");
                    if(!readOnly)Exec("PRAGMA synchronous=NORMAL");
                } catch { Dispose(); throw; }
            }
            internal bool Changed { get { return sqlite3_changes(Handle)!=0; } }
            internal void Check(int status) {
                if(status==0||status==100||status==101)return;
                token.ThrowIfCancellationRequested();
                throw new SearchDatabaseException("Search database error "+status+": "+(Handle==IntPtr.Zero?"open":Marshal.PtrToStringUni(sqlite3_errmsg16(Handle))));
            }
            internal void Exec(string sql) { Check(sqlite3_exec(Handle,Utf8(sql),IntPtr.Zero,IntPtr.Zero,IntPtr.Zero)); }
            internal Statement Prepare(string sql) { return new Statement(this,sql); }
            internal void Transaction(Action action) {
                Exec("BEGIN IMMEDIATE");
                try{action();Exec("COMMIT");}catch{sqlite3_exec(Handle,Utf8("ROLLBACK"),IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);throw;}
            }
            public void Dispose() { if(Handle!=IntPtr.Zero){sqlite3_close(Handle);Handle=IntPtr.Zero;}GC.KeepAlive(progress); }
        }

        sealed class Statement : IDisposable {
            readonly Connection db;
            IntPtr handle;
            internal Statement(Connection db,string sql) { this.db=db;db.Check(sqlite3_prepare_v2(db.Handle,Utf8(sql),-1,out handle,IntPtr.Zero)); }
            internal void Text(int index,string value){byte[] bytes=Utf8(value);db.Check(sqlite3_bind_text(handle,index,bytes,bytes.Length-1,new IntPtr(-1)));}
            internal void Texts(List<string> values) { for(int i=0;i<values.Count;i++)Text(i+1,values[i]); }
            internal void Integer(int index,long value) { db.Check(sqlite3_bind_int64(handle,index,value)); }
            internal void Blob(int index,float[] value) {
                if(value==null){db.Check(sqlite3_bind_null(handle,index));return;}
                var bytes=new byte[value.Length*sizeof(float)];Buffer.BlockCopy(value,0,bytes,0,bytes.Length);
                db.Check(sqlite3_bind_blob(handle,index,bytes,bytes.Length,new IntPtr(-1)));
            }
            internal bool Row() { int code=sqlite3_step(handle);db.Check(code);return code==100; }
            internal void Done() { if(Row())throw new IOException("Unexpected search database row."); }
            internal void Reset() { db.Check(sqlite3_reset(handle)); }
            internal long Number(int index) { return sqlite3_column_int64(handle,index); }
            internal string String(int index) { return Marshal.PtrToStringUni(sqlite3_column_text16(handle,index)); }
            internal bool ReadBlob(int column,byte[] buffer) {
                if(sqlite3_column_bytes(handle,column)!=buffer.Length)return false;
                Marshal.Copy(sqlite3_column_blob(handle,column),buffer,0,buffer.Length);return true;
            }
            public void Dispose() { if(handle!=IntPtr.Zero){sqlite3_finalize(handle);handle=IntPtr.Zero;} }
        }

        static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value+"\0"); }
        delegate int Progress();
        const string Sqlite="winsqlite3.dll";
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_close(IntPtr db);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_exec(IntPtr db,byte[] sql,IntPtr callback,IntPtr arg,IntPtr error);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr sqlite3_errmsg16(IntPtr db);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern void sqlite3_progress_handler(IntPtr db,int n,Progress callback,IntPtr data);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_changes(IntPtr db);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int count,out IntPtr statement,IntPtr tail);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_step(IntPtr s);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_reset(IntPtr s);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_finalize(IntPtr s);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_bind_text(IntPtr s,int index,byte[] value,int bytes,IntPtr destroy);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_bind_int64(IntPtr s,int index,long value);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_bind_null(IntPtr s,int index);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_bind_blob(IntPtr s,int index,byte[] bytes,int count,IntPtr destroy);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern long sqlite3_column_int64(IntPtr s,int index);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr sqlite3_column_text16(IntPtr s,int index);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr sqlite3_column_blob(IntPtr s,int index);
        [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int sqlite3_column_bytes(IntPtr s,int index);
    }
}
