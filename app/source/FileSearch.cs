using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Iris {
    internal sealed class SearchFile {
        public string Path;
        public long Length,Modified;
        public float[] Vector;
        public bool Image;
        internal string FoldedName;
    }
    internal sealed class SearchHit {
        internal SearchFile File;
        internal double Score;
        internal bool Visual;
    }
    internal static class SearchRanking {
        internal static string Fold(string value){
            value=value.Replace("\u00b4","");
            var b=new StringBuilder();foreach(char original in value.Normalize(NormalizationForm.FormKD)){
                var category=CharUnicodeInfo.GetUnicodeCategory(original);
                if(category==UnicodeCategory.NonSpacingMark||category==UnicodeCategory.SpacingCombiningMark||category==UnicodeCategory.EnclosingMark||category==UnicodeCategory.Format)continue;
                char c=char.ToLowerInvariant(original);
                if(c=='\''||c=='\u2019'||c=='\u2018'||c=='\u02bc'||c=='\u02bb'||c=='`'||c=='\u00b4'||c=='\u2032'||c=='\u201b')continue;
                if(c=='ß'){b.Append("ss");continue;}if(c=='æ'){b.Append("ae");continue;}if(c=='œ'){b.Append("oe");continue;}
                if(c=='ø')c='o';else if(c=='ł')c='l';else if(c=='đ'||c=='ð')c='d';else if(c=='ı')c='i';
                b.Append(c);
            }return b.ToString();
        }
        internal static List<SearchHit> Match(IEnumerable<SearchFile> files,string query,float[] vector,int limit){
            string normalized=Fold(query.Trim());if(normalized.Length==0||limit<=0)return new List<SearchHit>();
            var words=normalized.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
            var best=new List<SearchHit>();
            foreach(var file in files){
                string name=file.FoldedName??(file.FoldedName=Fold(System.IO.Path.GetFileName(file.Path)));bool lexical=true;
                foreach(string word in words)if(name.IndexOf(word,StringComparison.Ordinal)<0){lexical=false;break;}
                double score=0;
                if(lexical)score=name.StartsWith(normalized,StringComparison.Ordinal)?3:2;
                else if(vector!=null&&file.Vector!=null&&vector.Length==512&&file.Vector.Length==512){for(int i=0;i<512;i++)score+=(double)vector[i]*file.Vector[i];if(score<.23)continue;}
                else continue;
                if(best.Count==limit&&(score<best[best.Count-1].Score||score==best[best.Count-1].Score&&StringComparer.OrdinalIgnoreCase.Compare(file.Path,best[best.Count-1].File.Path)>=0))continue;
                int at=0;while(at<best.Count&&(best[at].Score>score||best[at].Score==score&&StringComparer.OrdinalIgnoreCase.Compare(best[at].File.Path,file.Path)<0))at++;
                best.Insert(at,new SearchHit{File=file,Visual=!lexical,Score=score});if(best.Count>limit)best.RemoveAt(best.Count-1);
            }return best;
        }
    }
    internal static class SearchCache {

        internal static List<SearchFile> Read(string path){return Entries(path).ToList();}

        internal static IEnumerable<SearchFile> Entries(string path){
            if(!File.Exists(path))yield break;
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,65536,FileOptions.SequentialScan))
            using(var r=new BinaryReader(stream,Encoding.UTF8)){
                if(stream.Length>2L*1024*1024*1024||r.ReadString()!="IRIS-SEARCH-1")throw new InvalidDataException("Invalid search index.");
                int count=r.ReadInt32();if(count<0||count>stream.Length/19)throw new InvalidDataException("Invalid search index count.");
                for(int i=0;i<count;i++){
                    var item=new SearchFile{Path=r.ReadString(),Length=r.ReadInt64(),Modified=r.ReadInt64(),Image=r.ReadBoolean()};
                    if(item.Path.Length>32768||!System.IO.Path.IsPathRooted(item.Path))throw new InvalidDataException("Invalid search path.");
                    item.FoldedName=SearchRanking.Fold(System.IO.Path.GetFileName(item.Path));
                    if(r.ReadBoolean()){item.Vector=new float[512];double norm=0;for(int j=0;j<512;j++){float v=r.ReadSingle();if(float.IsNaN(v)||float.IsInfinity(v))throw new InvalidDataException("Invalid embedding.");item.Vector[j]=v;norm+=(double)v*v;}if(Math.Abs(norm-1)>.02)throw new InvalidDataException("Invalid embedding length.");}
                    yield return item;
                }
            }
        }
        internal static void Write(string path,IEnumerable<SearchFile> source){
            string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            try{
                var files=source.ToArray();
                using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var w=new BinaryWriter(stream,Encoding.UTF8)){
                    w.Write("IRIS-SEARCH-1");w.Write(files.Length);foreach(var f in files){w.Write(f.Path);w.Write(f.Length);w.Write(f.Modified);w.Write(f.Image);w.Write(f.Vector!=null);if(f.Vector!=null)foreach(float v in f.Vector)w.Write(v);}w.Flush();stream.Flush(true);
                }
                if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);
            }finally{if(File.Exists(temporary))File.Delete(temporary);}
        }
    }
    internal sealed class SearchModelFile {
        internal string Name,Remote,Hash;
        internal long Size;
    }
    internal static class SearchModels {
        internal const string Revision="6b7c523703ae26e39be4b03774966f8571c7f523";
        internal static readonly SearchModelFile[] Files={
            new SearchModelFile{Name="text_model.onnx",Remote="onnx/text_model.onnx",Size=254058553,Hash="3f6571f5bad13a97c469c1622e1cfc4d9aef78b79fdbfcff804ca357bfada8cc"},
            new SearchModelFile{Name="vision_model.onnx",Remote="onnx/vision_model.onnx",Size=351685709,Hash="fd6e1402a588279d1723c7534d4bcba5bc0b14b47dfab0e46f8c47b8270d7d40"},
            new SearchModelFile{Name="tokenizer.json",Remote="tokenizer.json",Size=2224119,Hash="f7f3b7af117d467b58374797691a6438d3e6b9e9cef800dfd5dced7f697a90cd"}
        };
        internal static bool Present(string folder){return Files.All(f=>File.Exists(System.IO.Path.Combine(folder,f.Name))&&new FileInfo(System.IO.Path.Combine(folder,f.Name)).Length==f.Size);}
        internal static bool Valid(string path,SearchModelFile file){using(var s=File.OpenRead(path))using(var sha=SHA256.Create())return s.Length==file.Size&&BitConverter.ToString(sha.ComputeHash(s)).Replace("-","").Equals(file.Hash,StringComparison.OrdinalIgnoreCase);}
        internal static async Task Install(string folder,Action<double> progress,CancellationToken token){
            Directory.CreateDirectory(folder);long done=0,total=Files.Sum(f=>f.Size);
            using(var http=new HttpClient{Timeout=TimeSpan.FromMinutes(30)}){
                foreach(var file in Files){
                    token.ThrowIfCancellationRequested();string target=System.IO.Path.Combine(folder,file.Name);
                    if(File.Exists(target)&&await Task.Run(()=>Valid(target,file),token)){done+=file.Size;progress(done/(double)total);continue;}
                    string tmp=target+".download";
                    try{
                        using(var response=await http.GetAsync("https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/"+Revision+"/"+file.Remote,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false)){
                            response.EnsureSuccessStatusCode();using(var input=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using(var output=new FileStream(tmp,FileMode.Create,FileAccess.Write,FileShare.None,65536,true)){
                                var bytes=new byte[65536];int count;long current=0;var clock=Stopwatch.StartNew();
                                while((count=await input.ReadAsync(bytes,0,bytes.Length,token).ConfigureAwait(false))>0){current+=count;if(current>file.Size)throw new InvalidDataException("Model exceeds expected size.");await output.WriteAsync(bytes,0,count,token).ConfigureAwait(false);if(clock.ElapsedMilliseconds>150){progress((done+current)/(double)total);clock.Restart();}}
                            }
                        }
                        if(!await Task.Run(()=>Valid(tmp,file),token))throw new InvalidDataException("Model checksum mismatch.");
                        if(File.Exists(target))File.Replace(tmp,target,null);else File.Move(tmp,target);done+=file.Size;progress(done/(double)total);
                    }finally{if(File.Exists(tmp))File.Delete(tmp);}
                }
            }
        }
    }
    internal sealed class SearchImageException : Exception {internal SearchImageException(string message):base(message){}}
    internal sealed class SearchInference : IDisposable {
        sealed class Response {public float[] vector {get;set;}public string error {get;set;}public bool fatal {get;set;}}
        readonly SemaphoreSlim gate=new SemaphoreSlim(1);
        readonly string folder,executable;
        readonly Timer idleTimer;
        static readonly TimeSpan IdleLimit=TimeSpan.FromSeconds(30);
        Process process;
        string workerKind;
        DateTime lastUse;
        volatile bool disposed,releaseRequested;
        bool verified;
        internal SearchInference(string folder,string executable){this.folder=folder;this.executable=executable;idleTimer=new Timer(ReleaseIdle,null,Timeout.Infinite,Timeout.Infinite);}
        internal async Task<float[]> Encode(string kind,string value,CancellationToken token){
            await gate.WaitAsync(token).ConfigureAwait(false);
            try{
                token.ThrowIfCancellationRequested();if(disposed)throw new ObjectDisposedException("SearchInference");
                releaseRequested=false;
                // WinML can retain native allocations until its process exits. A
                // text query and a background image batch use separate lifetimes.
                if(process!=null&&workerKind!=kind)Stop(true);
                if(process==null||process.HasExited){
                    if(!verified){foreach(var file in SearchModels.Files){token.ThrowIfCancellationRequested();if(!SearchModels.Valid(System.IO.Path.Combine(folder,file.Name),file))throw new InvalidDataException("Model checksum mismatch.");}verified=true;}
                    if(process!=null)process.Dispose();
                    process=Process.Start(new ProcessStartInfo(executable,"\""+folder+"\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8});
                    workerKind=kind;
                    process.ErrorDataReceived+=delegate{};process.BeginErrorReadLine();
                }
                var serializer=new JavaScriptSerializer{MaxJsonLength=65536};
                await process.StandardInput.WriteLineAsync(serializer.Serialize(new {kind=kind,value=value})).ConfigureAwait(false);
                var read=process.StandardOutput.ReadLineAsync();
                // Drain an in-flight response even when a query is superseded, preserving pipe ordering.
                using(var timeout=new CancellationTokenSource()){
                    if(await Task.WhenAny(read,Task.Delay(TimeSpan.FromSeconds(90),timeout.Token)).ConfigureAwait(false)!=read){Stop();throw new TimeoutException("Local image search timed out.");}
                    timeout.Cancel();
                }
                string line=await read.ConfigureAwait(false);if(line==null)throw new IOException("Local image search stopped.");
                var response=serializer.Deserialize<Response>(line);if(response!=null&&response.error!=null&&!response.fatal)throw new SearchImageException(response.error);if(response==null||response.vector==null||response.vector.Length!=512)throw new InvalidDataException(response==null?"Invalid search response.":response.error??"Invalid search embedding.");
                token.ThrowIfCancellationRequested();return response.vector;
            }finally{
                lastUse=DateTime.UtcNow;
                if(disposed||releaseRequested)Stop();else ScheduleRelease(IdleLimit);
                gate.Release();
            }
        }
        void ScheduleRelease(TimeSpan delay){try{idleTimer.Change(delay,Timeout.InfiniteTimeSpan);}catch(ObjectDisposedException){}}
        void ReleaseIdle(object state){
            if(!gate.Wait(0))return;
            try{
                if(process==null)return;
                TimeSpan remaining=IdleLimit-(DateTime.UtcNow-lastUse);
                if(disposed||releaseRequested||remaining<=TimeSpan.Zero)Stop();else ScheduleRelease(remaining);
            }finally{gate.Release();}
        }
        internal void ReleaseWhenIdle(){releaseRequested=true;ReleaseIdle(null);}
        void Stop(bool wait=false){
            if(process==null)return;
            try{process.StandardInput.Close();if(wait)process.WaitForExit(1500);}
            catch(InvalidOperationException){}catch(IOException){}catch(System.ComponentModel.Win32Exception){}
            finally{process.Dispose();process=null;workerKind=null;}
        }
        public void Dispose(){disposed=true;idleTimer.Dispose();ReleaseWhenIdle();}
    }
}
