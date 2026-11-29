using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Iris {
    internal sealed class SearchDrive {
        internal string Root;internal DriveType Type;internal bool Ready;
    }
    internal static class SearchDrives {
        internal static string[] Select(IEnumerable<SearchDrive> drives){return FileSearchIndex.NormalizeRoots(drives.Where(d=>d.Ready&&(d.Type==DriveType.Fixed||d.Type==DriveType.Removable)).Select(d=>d.Root));}
        internal static string[] Read(){
            var drives=new List<SearchDrive>();
            foreach(var drive in DriveInfo.GetDrives())try{
                var type=drive.DriveType;if(type==DriveType.Fixed||type==DriveType.Removable)drives.Add(new SearchDrive{Root=drive.RootDirectory.FullName,Type=type,Ready=drive.IsReady});
            }catch(IOException){}catch(UnauthorizedAccessException){}
            return Select(drives);
        }
    }

    internal sealed class FileSearchIndex : IDisposable {
        const int BatchSize=2048;
        static readonly HashSet<string> ImageExtensions=new HashSet<string>(new[]{".jpg",".jpeg",".png",".bmp",".webp",".tif",".tiff"},StringComparer.OrdinalIgnoreCase);
        readonly string directory,legacyCache,modelFolder;
        readonly Func<bool> canAnalyze;
        readonly CancellationTokenSource lifetime=new CancellationTokenSource();
        readonly SemaphoreSlim scanGate=new SemaphoreSlim(1);
        readonly List<FileSystemWatcher> watchers=new List<FileSystemWatcher>();
        readonly SearchDatabase database;
        readonly SearchInference inference;
        readonly bool watchEnabled;
        readonly object imageLock=new object();
        readonly object queryLock=new object();
        readonly Dictionary<string,float[]> queryVectors=new Dictionary<string,float[]>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string,byte> changes=new ConcurrentDictionary<string,byte>(StringComparer.OrdinalIgnoreCase);
        volatile string[] folders=new string[0];
        volatile bool images,disposed,enumerating,analyzing;
        bool imageWanted,initialized;
        Task imageTask;
        int generation,scopeGeneration,timerPending,needFullScan;
        volatile int count,imageCount;
        Timer refreshTimer;
        internal Action Changed;
        internal int Skipped,FailedImages,FullScanCount,TextInferenceCount;
        internal bool Scanning {get{return enumerating||analyzing;}}
        internal string Error="";
        internal int Count {get{return count;}}
        internal int ImageCount {get{return imageCount;}}

        internal FileSearchIndex(string directory,string host,Func<bool> canAnalyze,bool watch=true,string modelDirectory=null){
            this.directory=Path.GetFullPath(directory);
            legacyCache=Path.Combine(this.directory,"index.bin");
            modelFolder=modelDirectory??Path.Combine(this.directory,"Models");
            database=new SearchDatabase(this.directory);
            inference=new SearchInference(modelFolder,host);
            this.canAnalyze=canAnalyze;
            watchEnabled=watch;
            if(watch)refreshTimer=new Timer(delegate{FlushChanges();},null,Timeout.Infinite,Timeout.Infinite);
        }

        internal static string[] NormalizeRoots(IEnumerable<string> source){
            var roots=new List<string>();foreach(string path in source??new string[0])try{
                if(string.IsNullOrWhiteSpace(path)||path.Length>32700||!Path.IsPathRooted(path))continue;roots.Add(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar);
            }catch(ArgumentException){}catch(NotSupportedException){}
            return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal async Task Load(CancellationToken token){
            using(var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token)){
                await scanGate.WaitAsync(linked.Token).ConfigureAwait(false);
                try{
                    enumerating=true;Notify();
                    await Task.Run(()=>Initialize(linked.Token),linked.Token).ConfigureAwait(false);
                }finally{enumerating=false;scanGate.Release();Notify();}
            }
        }

        void Initialize(CancellationToken token){
            if(initialized)return;
            if(database.Initialize(token)){
                var batch=new List<SearchFile>(BatchSize);
                var clock=Stopwatch.StartNew();
                using(var legacy=SearchCache.Entries(legacyCache).GetEnumerator()){
                    while(true){
                        token.ThrowIfCancellationRequested();
                        // A damaged legacy cache is replaceable by the normal drive scan.
                        try{if(!legacy.MoveNext())break;}
                        catch(IOException){Error="index";break;}
                        catch(ArgumentException){Error="index";break;}
                        batch.Add(legacy.Current);
                        if(batch.Count==BatchSize){database.Import(batch,token);batch.Clear();Thread.Sleep(3);}
                        if(clock.ElapsedMilliseconds>=700){UpdateCounts(token);Notify();clock.Restart();}
                    }
                }
                database.Import(batch,token);
                database.CompleteMigration(token);
            }
            UpdateCounts(token);
            initialized=true;
        }

        internal void Configure(IEnumerable<string> roots,bool semantic){
            string[] next=NormalizeRoots(roots);
            bool rootsChanged=!next.SequenceEqual(folders,StringComparer.OrdinalIgnoreCase)||generation==0;
            if(!rootsChanged&&images==semantic)return;
            Interlocked.Increment(ref generation);
            if(rootsChanged)Interlocked.Increment(ref scopeGeneration);
            folders=next;images=semantic;Error="";
            if(rootsChanged&&watchEnabled){
                foreach(var watcher in watchers)watcher.Dispose();
                watchers.Clear();changes.Clear();
                foreach(string folder in folders)try{
                    var w=new FileSystemWatcher(folder){IncludeSubdirectories=true,NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size};
                    w.Created+=delegate(object sender,FileSystemEventArgs e){QueueWatchedName(folder,e.Name,true);};
                    w.Changed+=delegate(object sender,FileSystemEventArgs e){QueueWatchedName(folder,e.Name,false);};
                    w.Deleted+=delegate(object sender,FileSystemEventArgs e){QueueWatchedName(folder,e.Name,false);};
                    w.Renamed+=delegate(object sender,RenamedEventArgs e){
                        QueueWatchedName(folder,e.OldName,false);
                        QueueWatchedName(folder,e.Name,true);
                    };
                    w.Error+=delegate{Schedule(true);};watchers.Add(w);w.EnableRaisingEvents=true;
                }catch(IOException){Skipped++;}catch(ArgumentException){Skipped++;}catch(UnauthorizedAccessException){Skipped++;}
                Schedule(true,true);
            }else if(watchEnabled&&database.Ready){
                if(semantic)StartImages();else inference.ReleaseWhenIdle();
            }
            Notify();
        }

        internal bool Allowed(string path){return folders.Any(root=>path.StartsWith(root,StringComparison.OrdinalIgnoreCase));}
        bool OwnPath(string path){return path.Equals(directory,StringComparison.OrdinalIgnoreCase)||path.StartsWith(directory+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);}
        void QueueWatchedName(string root,string name,bool scanTree){
            if(disposed||string.IsNullOrEmpty(name))return;
            // The root already ends in a separator. FullPath/OldFullPath can
            // throw on the watcher callback before the worker can skip a path.
            string path=root+name;
            if(!Allowed(path)||OwnPath(path))return;
            if(changes.Count<8192){if(scanTree)changes[path]=1;else changes.TryAdd(path,0);}
            else Interlocked.Exchange(ref needFullScan,1);
            Schedule(false);
        }
        void Schedule(bool full,bool immediate=false){
            if(disposed||!watchEnabled)return;if(full)Interlocked.Exchange(ref needFullScan,1);
            if(Interlocked.CompareExchange(ref timerPending,1,0)!=0)return;
            try{refreshTimer.Change(immediate?10:900,Timeout.Infinite);}catch(ObjectDisposedException){Interlocked.Exchange(ref timerPending,0);}
        }

        async void FlushChanges(){
            if(disposed)return;
            try{
                if(Interlocked.Exchange(ref needFullScan,0)!=0)await Refresh(lifetime.Token,false).ConfigureAwait(false);
                else{
                    var token=lifetime.Token;
                    await scanGate.WaitAsync(token).ConfigureAwait(false);
                    try{
                        Initialize(token);
                        var paths=new List<KeyValuePair<string,byte>>();
                        foreach(var pair in changes){byte kind;if(changes.TryRemove(pair.Key,out kind))paths.Add(new KeyValuePair<string,byte>(pair.Key,kind));}
                        ApplyPaths(paths,token);
                    }finally{scanGate.Release();}
                    Notify();Task pendingImages=StartImages();
                }
            }catch(OperationCanceledException){}catch(Exception){Error="scan";Notify();}
            finally{
                Interlocked.Exchange(ref timerPending,0);
                if(Volatile.Read(ref needFullScan)!=0||!changes.IsEmpty)Schedule(false);
            }
        }

        void ApplyPaths(List<KeyValuePair<string,byte>> paths,CancellationToken token){
            var batch=new List<SearchFile>(Math.Min(paths.Count,BatchSize));
            var possibleFolders=new List<string>();
            foreach(var entry in paths){
                string path=entry.Key;
                token.ThrowIfCancellationRequested();if(!Allowed(path)||OwnPath(path))continue;
                try{
                    var attributes=File.GetAttributes(path);
                    if(Skippable(attributes)){database.Remove(path,token);continue;}
                    if((attributes&FileAttributes.Directory)!=0){if(entry.Value!=0)possibleFolders.Add(path);}
                    else AddFile(new FileInfo(path),batch);
                    if(batch.Count==BatchSize)Commit(batch,0,token,false);
                }catch(FileNotFoundException){database.Remove(path,token);}
                catch(DirectoryNotFoundException){database.Remove(path,token);}
                catch(IOException){Skipped++;}
                catch(UnauthorizedAccessException){Skipped++;}
            }
            Commit(batch,0,token,false);
            // Directory metadata changes are common. Newly created and renamed trees
            // need a targeted scan, while an already indexed tree is maintained by its own events.
            foreach(string directoryPath in possibleFolders)Scan(new[]{directoryPath},0,token,scopeGeneration);
            UpdateCounts(token);
        }

        internal async Task Refresh(CancellationToken token,bool waitForImages=true){
            using(var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token)){
                await scanGate.WaitAsync(linked.Token).ConfigureAwait(false);
                int started=scopeGeneration;
                try{
                    FullScanCount++;enumerating=true;Error="";Skipped=FailedImages=0;Notify();
                    string[] roots=folders;
                    await Task.Run(()=>{
                        var thread=Thread.CurrentThread;var previousPriority=thread.Priority;
                        try{
                            thread.Priority=ThreadPriority.BelowNormal;
                            Initialize(linked.Token);
                            long seen=DateTime.UtcNow.Ticks;
                            Scan(roots,seen,linked.Token,started);
                            if(started==scopeGeneration){database.Reconcile(roots,seen,linked.Token);UpdateCounts(linked.Token);}
                        }finally{thread.Priority=previousPriority;}
                    },linked.Token).ConfigureAwait(false);
                }finally{enumerating=false;scanGate.Release();if(started!=scopeGeneration&&watchEnabled)Schedule(true);Notify();}
                Task work=StartImages();if(waitForImages&&work!=null)await work.ConfigureAwait(false);
            }
        }

        static bool Skippable(FileAttributes attributes){return (attributes&(FileAttributes.ReparsePoint|FileAttributes.Offline|(FileAttributes)0x440000))!=0;}
        void AddFile(FileInfo info,List<SearchFile> target){
            target.Add(new SearchFile{Path=info.FullName,Length=info.Length,Modified=info.LastWriteTimeUtc.Ticks,Image=ImageExtensions.Contains(info.Extension)});
        }
        void Scan(string[] roots,long seen,CancellationToken token,int started){
            var pending=new Stack<string>(roots);
            var batch=new List<SearchFile>(BatchSize);
            var clock=Stopwatch.StartNew();
            var thread=Thread.CurrentThread;
            var priority=thread.Priority;
            thread.Priority=ThreadPriority.BelowNormal;
            try{
                while(pending.Count>0){
                    token.ThrowIfCancellationRequested();if(started!=scopeGeneration)return;
                    string folder=pending.Pop();if(OwnPath(folder))continue;
                    try{
                        var dir=new DirectoryInfo(folder);
                        if(Skippable(dir.Attributes)){Skipped++;continue;}
                        foreach(var entry in dir.EnumerateFileSystemInfos()){
                            token.ThrowIfCancellationRequested();if(started!=scopeGeneration)return;
                            if(OwnPath(entry.FullName))continue;
                            if(Skippable(entry.Attributes)){Skipped++;continue;}
                            if((entry.Attributes&FileAttributes.Directory)!=0){pending.Push(entry.FullName);continue;}
                            try{AddFile((FileInfo)entry,batch);}catch(IOException){Skipped++;}catch(UnauthorizedAccessException){Skipped++;}
                            if(batch.Count==BatchSize){Commit(batch,seen,token,false);Thread.Sleep(3);}
                            if(clock.ElapsedMilliseconds>=700){Commit(batch,seen,token);clock.Restart();}
                        }
                    }catch(DirectoryNotFoundException){Skipped++;}
                    catch(UnauthorizedAccessException){Skipped++;}
                    catch(IOException){Skipped++;}
                }
                Commit(batch,seen,token);
            }finally{thread.Priority=priority;}
        }

        void Commit(List<SearchFile> batch,long seen,CancellationToken token,bool publish=true){
            database.Store(batch,seen,token);
            batch.Clear();
            if(publish){UpdateCounts(token);Notify();}
        }
        void UpdateCounts(CancellationToken token){int[] counts=database.Counts(token);count=counts[0];imageCount=counts[1];}

        Task StartImages(){
            if(!images||disposed||Error=="model"||!database.Ready||!SearchModels.Present(modelFolder))return null;
            lock(imageLock){imageWanted=true;if(imageTask==null)imageTask=Task.Run(()=>ImageLoop());return imageTask;}
        }
        async Task ImageLoop(){
            try{
                while(true){
                    lock(imageLock){
                        if(!imageWanted||disposed||!images){analyzing=false;imageTask=null;break;}
                        imageWanted=false;
                    }
                    var token=lifetime.Token;
                    int started=generation;
                    var clock=Stopwatch.StartNew();
                    while(images&&started==generation){
                        var next=database.NextImages(folders,token);
                        if(next.Count==0)break;
                        analyzing=true;Notify();
                        foreach(var file in next){
                            while(!canAnalyze()&&images&&started==generation)await Task.Delay(1000,token).ConfigureAwait(false);
                            if(!images||started!=generation)break;
                            float[] vector=null;
                            try{vector=await inference.Encode("image",file.Path,token).ConfigureAwait(false);}
                            catch(SearchImageException){FailedImages++;}
                            if(!images||started!=generation)break;
                            database.FinishImage(file,vector,token);
                            if(clock.ElapsedMilliseconds>=700){UpdateCounts(token);Notify();clock.Restart();}
                            await Task.Delay(150,token).ConfigureAwait(false);
                        }
                    }
                    UpdateCounts(token);
                }
            }catch(OperationCanceledException){EndImageLoop();}
            catch(Exception){Error="model";EndImageLoop();}
            finally{Notify();}
        }
        void EndImageLoop(){lock(imageLock){imageTask=null;imageWanted=false;analyzing=false;}}

        internal List<SearchHit> Names(string query,int limit,CancellationToken token=default(CancellationToken)){
            return database.Names(query,limit,folders,token);
        }
        internal async Task<List<SearchHit>> Search(string query,CancellationToken token){
            string[] scope=folders;
            var hits=database.Names(query,40,scope,token);
            if(hits.Count==40||!images||query.Trim().Length<3||ImageCount==0)return hits;
            string key=query.Trim();float[] vector;
            lock(queryLock)queryVectors.TryGetValue(key,out vector);
            if(vector==null){
                Interlocked.Increment(ref TextInferenceCount);vector=await inference.Encode("text",query,token).ConfigureAwait(false);
                lock(queryLock){if(queryVectors.Count>=32)queryVectors.Clear();queryVectors[key]=vector;}
            }
            token.ThrowIfCancellationRequested();
            var lexicalPaths=new HashSet<string>(hits.Select(hit=>hit.File.Path),StringComparer.OrdinalIgnoreCase);
            var visual=SearchRanking.Match(database.Images(scope,token).Where(file=>!lexicalPaths.Contains(file.Path)),query,vector,40-hits.Count);
            hits.AddRange(visual);
            return hits;
        }

        void Notify(){var callback=Changed;if(!disposed&&callback!=null)callback();}
        public void Dispose(){disposed=true;lifetime.Cancel();Changed=null;if(refreshTimer!=null)refreshTimer.Dispose();foreach(var w in watchers)w.Dispose();inference.Dispose();}
    }
}
