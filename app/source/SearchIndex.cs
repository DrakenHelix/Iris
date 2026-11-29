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
        readonly string cache,modelFolder;
        readonly Func<bool> canAnalyze;
        readonly CancellationTokenSource lifetime=new CancellationTokenSource();
        readonly SemaphoreSlim scanGate=new SemaphoreSlim(1),saveGate=new SemaphoreSlim(1);
        readonly List<FileSystemWatcher> watchers=new List<FileSystemWatcher>();
        readonly SearchInference inference;
        readonly bool watchEnabled;
        readonly object imageLock=new object();
        readonly object queryLock=new object();
        readonly Dictionary<string,float[]> queryVectors=new Dictionary<string,float[]>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string,byte> changes=new ConcurrentDictionary<string,byte>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string,long> rejectedImages=new ConcurrentDictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        ConcurrentDictionary<string,SearchFile> files=new ConcurrentDictionary<string,SearchFile>(StringComparer.OrdinalIgnoreCase);
        string[] folders=new string[0];
        volatile bool images,disposed,enumerating,analyzing;
        bool imageWanted;
        Task imageTask;
        int generation,timerPending,needFullScan,dirty;
        Timer refreshTimer,persistTimer;
        internal Action Changed;
        internal int Skipped,FailedImages;
        internal int FullScanCount;
        internal int TextInferenceCount;
        internal bool Scanning {get{return enumerating||analyzing;}}
        internal string Error="";
        internal int Count {get{return files.Count;}}
        internal int ImageCount {get{return files.Count(p=>p.Value.Vector!=null);}}
        internal FileSearchIndex(string directory,string host,Func<bool> canAnalyze,bool watch=true,string modelDirectory=null){cache=Path.Combine(directory,"index.bin");modelFolder=modelDirectory??Path.Combine(directory,"Models");inference=new SearchInference(modelFolder,host);this.canAnalyze=canAnalyze;watchEnabled=watch;if(watch)persistTimer=new Timer(delegate{PersistQuietly();},null,30000,30000);}
        async void PersistQuietly(){if(disposed||Interlocked.CompareExchange(ref dirty,0,0)==0)return;try{await Save(lifetime.Token).ConfigureAwait(false);}catch(OperationCanceledException){}catch(Exception){Error="save";Notify();}}
        internal static string[] NormalizeRoots(IEnumerable<string> source){
            var roots=new List<string>();foreach(string path in source??new string[0])try{
                if(string.IsNullOrWhiteSpace(path)||path.Length>32700||!Path.IsPathRooted(path))continue;roots.Add(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar);
            }catch(ArgumentException){}catch(NotSupportedException){}
            return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        internal async Task Load(CancellationToken token){
            try{var loaded=await Task.Run(()=>SearchCache.Read(cache),token).ConfigureAwait(false);files=new ConcurrentDictionary<string,SearchFile>(loaded.GroupBy(f=>f.Path,StringComparer.OrdinalIgnoreCase).Select(g=>new KeyValuePair<string,SearchFile>(g.Key,g.First())),StringComparer.OrdinalIgnoreCase);}
            catch(IOException){Error="index";}catch(ArgumentException){Error="index";}Notify();
        }
        internal void Configure(IEnumerable<string> roots,bool semantic){
            Interlocked.Increment(ref generation);folders=NormalizeRoots(roots);images=semantic;Error="";rejectedImages.Clear();
            files=new ConcurrentDictionary<string,SearchFile>(files.Where(pair=>Allowed(pair.Key)),StringComparer.OrdinalIgnoreCase);
            foreach(var watcher in watchers)watcher.Dispose();watchers.Clear();
            if(refreshTimer!=null)refreshTimer.Dispose();timerPending=0;changes.Clear();
            refreshTimer=new Timer(delegate{FlushChanges();},null,Timeout.Infinite,Timeout.Infinite);
            if(watchEnabled)foreach(string folder in folders)try{
                var w=new FileSystemWatcher(folder){IncludeSubdirectories=true,NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size};
                FileSystemEventHandler change=delegate(object sender,FileSystemEventArgs e){QueuePath(e.FullPath);};w.Created+=change;w.Changed+=change;w.Deleted+=change;
                w.Renamed+=delegate(object sender,RenamedEventArgs e){QueuePath(e.OldFullPath);QueuePath(e.FullPath);};
                w.Error+=delegate{Schedule(true);};watchers.Add(w);w.EnableRaisingEvents=true;
            }catch(IOException){Skipped++;}catch(ArgumentException){Skipped++;}catch(UnauthorizedAccessException){Skipped++;}
            Interlocked.Exchange(ref dirty,1);if(watchEnabled)Schedule(true,true);Notify();
        }
        internal bool Allowed(string path){return folders.Any(root=>path.StartsWith(root,StringComparison.OrdinalIgnoreCase));}
        bool OwnPath(string path){string directory=Path.GetDirectoryName(cache);return path.Equals(directory,StringComparison.OrdinalIgnoreCase)||path.StartsWith(directory+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);}
        void QueuePath(string path){if(disposed||!Allowed(path)||OwnPath(path))return;if(changes.Count<8192)changes[path]=0;else Interlocked.Exchange(ref needFullScan,1);Schedule(false);}
        void Schedule(bool full,bool immediate=false){
            if(disposed||!watchEnabled)return;if(full)Interlocked.Exchange(ref needFullScan,1);
            if(Interlocked.CompareExchange(ref timerPending,1,0)!=0)return;
            try{refreshTimer.Change(immediate?10:900,Timeout.Infinite);}catch(ObjectDisposedException){Interlocked.Exchange(ref timerPending,0);}
        }
        async void FlushChanges(){
            Interlocked.Exchange(ref timerPending,0);if(disposed)return;
            try{
                if(Interlocked.Exchange(ref needFullScan,0)!=0){await Refresh(lifetime.Token,false).ConfigureAwait(false);}
                else{
                    string[] paths=changes.Keys.ToArray();foreach(string path in paths){byte ignored;changes.TryRemove(path,out ignored);}
                    await Task.Run(()=>ApplyPaths(paths,lifetime.Token),lifetime.Token).ConfigureAwait(false);
                    Interlocked.Exchange(ref dirty,1);Notify();Task pending=StartImages();
                }
            }catch(OperationCanceledException){}catch(Exception){Error="scan";Notify();}
        }
        void ApplyPaths(string[] paths,CancellationToken token){
            var target=files;foreach(string path in paths){token.ThrowIfCancellationRequested();if(!Allowed(path)||OwnPath(path))continue;
                try{
                    if(Directory.Exists(path)){Scan(new[]{path},target,false,token,generation);continue;}
                    if(File.Exists(path)){UpdateFile(new FileInfo(path),target);continue;}
                    SearchFile removed;target.TryRemove(path,out removed);string prefix=path.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
                    foreach(var entry in target)if(entry.Key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))target.TryRemove(entry.Key,out removed);
                }catch(IOException){Skipped++;}catch(UnauthorizedAccessException){Skipped++;}
            }
        }
        internal async Task Refresh(CancellationToken token,bool waitForImages=true){
            using(var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token)){
                if(!await scanGate.WaitAsync(0,linked.Token).ConfigureAwait(false)){if(watchEnabled)Schedule(true);return;}
                int started=generation;
                try{FullScanCount++;enumerating=true;Error="";Skipped=FailedImages=0;Notify();var target=files;string[] roots=folders.ToArray();await Task.Run(()=>Scan(roots,target,true,linked.Token,started),linked.Token).ConfigureAwait(false);await Save(linked.Token).ConfigureAwait(false);}
                finally{enumerating=false;scanGate.Release();if(started!=generation&&watchEnabled)Schedule(true);Notify();}
                Task work=StartImages();if(waitForImages&&work!=null)await work.ConfigureAwait(false);
            }
        }
        static bool Skippable(FileAttributes attributes){return (attributes&(FileAttributes.ReparsePoint|FileAttributes.Offline|(FileAttributes)0x440000))!=0;}
        void UpdateFile(FileInfo info,ConcurrentDictionary<string,SearchFile> target){
            try{
                if(Skippable(info.Attributes)||OwnPath(info.FullName))return;
                SearchFile old;long length=info.Length,modified=info.LastWriteTimeUtc.Ticks;
                if(target.TryGetValue(info.FullName,out old)&&old.Length==length&&old.Modified==modified)return;
                string ext=info.Extension.ToLowerInvariant();target[info.FullName]=new SearchFile{Path=info.FullName,FoldedName=SearchRanking.Fold(info.Name),Length=length,Modified=modified,Image=new[]{".jpg",".jpeg",".png",".bmp",".webp",".tif",".tiff"}.Contains(ext)};
                Interlocked.Exchange(ref dirty,1);
            }catch(IOException){Skipped++;}catch(UnauthorizedAccessException){Skipped++;}
        }
        void Scan(string[] roots,ConcurrentDictionary<string,SearchFile> target,bool reconcile,CancellationToken token,int started){
            var seen=reconcile?new HashSet<string>(StringComparer.OrdinalIgnoreCase):null;
            var pending=new Queue<string>(roots);var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var clock=Stopwatch.StartNew();long began=DateTime.UtcNow.Ticks;int batch=0;
            var thread=Thread.CurrentThread;var priority=thread.Priority;thread.Priority=ThreadPriority.BelowNormal;
            try{while(pending.Count>0){
                token.ThrowIfCancellationRequested();if(started!=generation)return;string folder=pending.Dequeue();if(!visited.Add(folder)||OwnPath(folder))continue;
                try{
                    var directory=new DirectoryInfo(folder);if(Skippable(directory.Attributes)){Skipped++;continue;}
                    foreach(var entry in directory.EnumerateFileSystemInfos()){
                        token.ThrowIfCancellationRequested();if(started!=generation)return;if(OwnPath(entry.FullName))continue;
                        if(Skippable(entry.Attributes)){Skipped++;continue;}
                        if((entry.Attributes&FileAttributes.Directory)!=0){pending.Enqueue(entry.FullName);continue;}
                        if(seen!=null)seen.Add(entry.FullName);UpdateFile((FileInfo)entry,target);
                        if(++batch%256==0){if(clock.ElapsedMilliseconds>=700){Notify();clock.Restart();}Thread.Sleep(1);}
                    }
                }catch(IOException){Skipped++;}catch(UnauthorizedAccessException){Skipped++;}
            }
            if(seen!=null&&started==generation)foreach(var entry in target)if(!seen.Contains(entry.Key)&&entry.Value.Modified<began){SearchFile ignored;target.TryRemove(entry.Key,out ignored);}
            }finally{thread.Priority=priority;}
        }
        Task StartImages(){
            if(!images||disposed||Error=="model"||!SearchModels.Present(modelFolder))return null;
            lock(imageLock){imageWanted=true;if(imageTask==null||imageTask.IsCompleted)imageTask=Task.Run(()=>ImageLoop());return imageTask;}
        }
        async Task ImageLoop(){
            try{while(true){
                lock(imageLock){if(!imageWanted||disposed){imageTask=null;return;}imageWanted=false;}
                analyzing=true;Notify();int started=generation,batch=0;var clock=Stopwatch.StartNew();
                foreach(var pair in files){
                    var token=lifetime.Token;token.ThrowIfCancellationRequested();if(!images||started!=generation)break;
                    var file=pair.Value;long rejected;if(!file.Image||file.Vector!=null||rejectedImages.TryGetValue(file.Path,out rejected)&&rejected==file.Modified)continue;
                    while(!canAnalyze()){await Task.Delay(1000,token).ConfigureAwait(false);if(!images||started!=generation)break;}
                    if(!images||started!=generation)break;
                    try{var vector=await inference.Encode("image",file.Path,token).ConfigureAwait(false);SearchFile current;if(files.TryGetValue(file.Path,out current)&&ReferenceEquals(current,file)){file.Vector=vector;Interlocked.Exchange(ref dirty,1);}}
                    catch(OperationCanceledException){throw;}catch(SearchImageException){rejectedImages[file.Path]=file.Modified;FailedImages++;}catch(Exception){Error="model";break;}
                    Notify();if(++batch%50==0&&clock.Elapsed.TotalSeconds>=30){await Save(token).ConfigureAwait(false);clock.Restart();}await Task.Delay(150,token).ConfigureAwait(false);
                }
                await Save(lifetime.Token).ConfigureAwait(false);analyzing=false;Notify();if(Error=="model"){lock(imageLock){imageWanted=false;imageTask=null;}return;}
            }}catch(OperationCanceledException){}catch(Exception){Error="model";}finally{analyzing=false;Notify();}
        }
        async Task Save(CancellationToken token){
            await saveGate.WaitAsync(token).ConfigureAwait(false);try{Interlocked.Exchange(ref dirty,0);var snapshot=files.Select(p=>p.Value).ToArray();await Task.Run(()=>SearchCache.Write(cache,snapshot),token).ConfigureAwait(false);}catch{Interlocked.Exchange(ref dirty,1);throw;}finally{saveGate.Release();}
        }
        internal List<SearchHit> Names(string query,int limit){return SearchRanking.Match(files.Where(p=>Allowed(p.Key)).Select(p=>p.Value),query,null,limit);}
        internal async Task<List<SearchHit>> Search(string query,CancellationToken token){
            float[] vector=null;if(images&&query.Trim().Length>=3&&ImageCount>0){
                string key=query.Trim();lock(queryLock)queryVectors.TryGetValue(key,out vector);
                if(vector==null){Interlocked.Increment(ref TextInferenceCount);vector=await inference.Encode("text",query,token).ConfigureAwait(false);lock(queryLock){if(queryVectors.Count>=32)queryVectors.Clear();queryVectors[key]=vector;}}
            }
            token.ThrowIfCancellationRequested();return SearchRanking.Match(files.Where(p=>Allowed(p.Key)).Select(p=>p.Value),query,vector,40);
        }
        void Notify(){var callback=Changed;if(!disposed&&callback!=null)callback();}
        public void Dispose(){disposed=true;lifetime.Cancel();Changed=null;if(refreshTimer!=null)refreshTimer.Dispose();if(persistTimer!=null)persistTimer.Dispose();foreach(var w in watchers)w.Dispose();inference.Dispose();}
    }
}
