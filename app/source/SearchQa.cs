using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Iris {
    internal static class SearchQa {
        internal static void Assert(bool condition,string message){if(!condition)throw new Exception(message);}
        internal static void Run(){
            string qa=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Data-qa");Directory.CreateDirectory(qa);var report=new List<string>();NotchWindow window=null;
            try{
                bool gamingStartupOnly=Environment.GetCommandLineArgs().Contains("--gaming-startup-qa");
                if(!gamingStartupOnly)Task.Run(()=>Core(qa,report)).GetAwaiter().GetResult();
                RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;var app=new App();SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));window=new NotchWindow(false);
                Assert(new WindowInteropHelper(window).Handle==IntPtr.Zero,"QA created a native window handle.");
                if(gamingStartupOnly)window.VerifyGameResolutionDuringStartup(report);
                else {window.VerifySearchHeadless(report);window.VerifyIdlePlayer(report);window.VerifyHeadlessMedia(report);}
                Assert(new WindowInteropHelper(window).Handle==IntPtr.Zero,"QA displayed or created a window.");
                report.Add((gamingStartupOnly?"ALL GAMING STARTUP CHECKS PASSED.":"ALL SEARCH CHECKS PASSED.")+" No shown windows, live input, personal folders, provider actions, clipboard or installed Iris instance.");
            }catch(Exception ex){Environment.ExitCode=1;report.Add("FAILED: "+ex);}
            finally{if(window!=null)window.Close();File.WriteAllLines(Path.Combine(qa,"search-test.txt"),report);}
        }
        static async Task Core(string qa,List<string> report){
            string fixture=Path.Combine(qa,"search-fixtures-"+Guid.NewGuid().ToString("N")),folder=Path.Combine(fixture,"chosen"),other=Path.Combine(fixture,"other"),indexFolder=Path.Combine(fixture,"index");Directory.CreateDirectory(folder);Directory.CreateDirectory(other);
            string named=Path.Combine(folder,"PlayStation manual.txt"),image=Path.Combine(folder,"Foto 2026.png"),removed=Path.Combine(folder,"remove.txt");
            File.WriteAllText(named,"fixture");File.WriteAllText(image,"fixture, not an actual image");File.WriteAllText(removed,"fixture");File.WriteAllText(Path.Combine(other,"secret.txt"),"excluded fixture");
            var automatic=SearchDrives.Select(new[]{new SearchDrive{Root=folder,Type=DriveType.Fixed,Ready=true},new SearchDrive{Root=other,Type=DriveType.Removable,Ready=true},new SearchDrive{Root=fixture,Type=DriveType.Network,Ready=true},new SearchDrive{Root=fixture,Type=DriveType.CDRom,Ready=true},new SearchDrive{Root=fixture,Type=DriveType.Fixed,Ready=false}});
            Assert(automatic.SequenceEqual(FileSearchIndex.NormalizeRoots(new[]{folder,other})),"Automatic drive selection did not include every ready local disk or included an unavailable/network drive.");
            using(var all=new FileSearchIndex(indexFolder+"-all", "unused-qa-host",()=>true,false)){
                all.Configure(automatic,false);await all.Refresh(CancellationToken.None);Assert(all.Count==4&&all.Names("secret",5).Count==1,"Automatic search did not cover both fixture drives.");
                all.Configure(new[]{folder},false);Assert(all.Names("secret",5).Count==0,"Disconnected-drive results remained searchable.");all.Configure(automatic,false);await all.Refresh(CancellationToken.None);Assert(all.Names("secret",5).Count==1,"Reconnected-drive files did not return.");
            }
            report.Add("PASS: automatic drive selection, both fixture drives, disconnect/reconnect; no real drive contents scanned.");
            await Task.WhenAll(Enumerable.Range(0,16).Select(i=>Task.Run(()=>{var icon=NativeIcons.Get(named);Assert(icon==null||icon.IsFrozen,"Background shell icon is not frozen.");})));
            using(var index=new FileSearchIndex(indexFolder,"unused-qa-host",()=>true,false)){
                index.Configure(new[]{folder},false);await index.Refresh(CancellationToken.None);
                Assert(index.Count==3&&index.Names("Play",10).Single().File.Path==named,"Selected-root filename search failed.");Assert(index.Names("secret",10).Count==0&&!index.Allowed(Path.Combine(other,"secret.txt")),"Search escaped chosen roots.");
                File.Delete(removed);File.WriteAllText(Path.Combine(folder,"New photo.txt"),"fixture");await index.Refresh(CancellationToken.None);Assert(index.Count==3&&index.Names("remove",10).Count==0&&index.Names("new",10).Count==1,"Incremental delete/create detection failed.");
                using(var cancel=new CancellationTokenSource()){cancel.Cancel();bool canceled=false;try{await index.Refresh(cancel.Token);}catch(OperationCanceledException){canceled=true;}Assert(canceled,"Refresh ignored cancellation.");}
                index.Configure(new string[0],false);Assert(index.Names("Play",10).Count==0,"Removing a root left results accessible.");await index.Refresh(CancellationToken.None);
            }
            report.Add("PASS: real fixture-only directory scans, incremental create/delete, chosen-root isolation, root removal and cancellation.");
            string watchedCache=Path.Combine(folder,"IrisSearchCache");Directory.CreateDirectory(watchedCache);
            using(var watched=new FileSearchIndex(watchedCache,"unused-qa-host",()=>true,true)){
                watched.Configure(new[]{folder},false);for(int i=0;i<100&&(watched.Count!=3||watched.Scanning||watched.FullScanCount==0);i++)await Task.Delay(50);
                int scans=watched.FullScanCount;Assert(watched.Count==3,"Initial watcher fixture scan failed.");
                string newFile=Path.Combine(folder,"Watcher-created.txt");File.WriteAllText(newFile,"fixture");for(int i=0;i<100&&watched.Names("Watcher-created",5).Count==0;i++)await Task.Delay(50);
                Assert(watched.Names("Watcher-created",5).Count==1&&watched.FullScanCount==scans,"A file change triggered a full rescan or was missed.");
                File.Delete(newFile);for(int i=0;i<100&&watched.Names("Watcher-created",5).Count!=0;i++)await Task.Delay(50);Assert(watched.Names("Watcher-created",5).Count==0,"Watcher deletion remained in search.");
                await VerifyLongRename(watched,folder,scans,report);
            }
            report.Add("PASS: real fixture-only filesystem notifications update creation/deletion without rescanning all drives; own search-cache directory excluded.");
            var v=new float[512];v[0]=1;var different=new float[512];different[1]=1;
            var files=new[]{new SearchFile{Path=named},new SearchFile{Path=image,Vector=v},new SearchFile{Path=Path.Combine(folder,"another.png"),Vector=different}};
            var matches=SearchRanking.Match(files,"PlayStation",v,40);Assert(matches.Count==2&&matches[0].File.Path==named&&matches[1].File.Path==image&&matches[1].Visual,"Semantic filename-independent ranking failed.");
            foreach(var pair in new[]{new[]{"Pokémon.png","pokemon"},new[]{"Poke\u0301mon.png","pokemon"},new[]{"Assassin’s Creed.png","assassins creed"},new[]{"Assassin's Creed.png","assassin’s creed"},new[]{"Café.jpg","cafe"},new[]{"I\u0301ris.png","iris"},new[]{"Straße.txt","strasse"},new[]{"lʼimage.png","limage"}}){
                var sample=new SearchFile{Path=Path.Combine(folder,pair[0])};Assert(SearchRanking.Match(new[]{sample},pair[1],null,5).Count==1,"Accent/apostrophe-insensitive filename search failed: "+pair[0]);
            }
            report.Add("PASS: filename matching ignores composed/decomposed accents and straight, curly and modifier apostrophes; Pokemon/Pokémon, cafe/Café, Iris/Íris and assassins/Assassin’s fixtures.");
            SearchCache.Write(Path.Combine(indexFolder,"roundtrip.bin"),files);var read=SearchCache.Read(Path.Combine(indexFolder,"roundtrip.bin"));Assert(read.Count==3&&read[1].Vector.SequenceEqual(v),"Search cache roundtrip failed.");
            var large=Enumerable.Range(0,100005).Select(i=>new SearchFile{Path=Path.Combine(folder,"index-entry-"+i+".txt")});SearchCache.Write(Path.Combine(indexFolder,"large.bin"),large);Assert(SearchCache.Read(Path.Combine(indexFolder,"large.bin")).Count==100005,"The old 100,000-file truncation is still present.");
            File.WriteAllText(Path.Combine(indexFolder,"corrupt.bin"),"invalid");bool rejected=false;try{SearchCache.Read(Path.Combine(indexFolder,"corrupt.bin"));}catch(IOException){rejected=true;}Assert(rejected,"Corrupt index accepted.");
            var many=Enumerable.Range(0,50000).Select(i=>new SearchFile{Path=Path.Combine(folder,"photo "+i+".jpg")}).ToArray();var watch=Stopwatch.StartNew();var hits=SearchRanking.Match(many,"photo 123",null,40);watch.Stop();Assert(hits.Count>0,"Large filename index yielded no results.");report.Add("PASS: semantic ranking fixture, cache validation/roundtrip; 50,000 filename entries searched in "+watch.ElapsedMilliseconds+" ms (fixture benchmark, not an end-to-end latency claim).");
            await CheckDiskIndex(indexFolder,folder,files,report);
            string[] args=Environment.GetCommandLineArgs();int fixtureAt=Array.IndexOf(args,"--search-model-fixture");
            if(fixtureAt>=0){
                string models=args[fixtureAt+1],sample=args[fixtureAt+2];File.Copy(sample,image,true);
                for(int broken=0;broken<6;broken++)File.WriteAllText(Path.Combine(folder,"broken-"+broken+".png"),"invalid image fixture");
                await SearchModels.Install(models,delegate{},CancellationToken.None); // Existing pinned fixture files: verifies hashes, no download.
                using(var index=new FileSearchIndex(indexFolder,Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Iris.SearchHost.exe"),()=>true,false,models)){
                    index.Configure(new[]{folder},true);await index.Refresh(CancellationToken.None);Assert(index.ImageCount==1&&index.FailedImages==6&&index.Error!="model","Broken images stopped indexing valid images.");
                    string modelHost=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Iris.SearchHost.exe");
                    int imageWorker=OwnSearchWorker(modelHost);
                    var actual=await index.Search("a photo of a cat",CancellationToken.None);Assert(actual.Any(h=>h.File.Path==image&&h.Visual),"Real CLIP image search failed for an unrelated filename.");
                    int textWorker=OwnSearchWorker(modelHost);
                    Assert(imageWorker!=0&&textWorker!=0&&imageWorker!=textWorker,"Text search retained the vision model process.");
                    int textRequests=index.TextInferenceCount;await index.Search("a photo of a cat",CancellationToken.None);Assert(index.TextInferenceCount==textRequests,"Unchanged background query reran the text model.");
                    report.Add("PASS: actual parent index → hidden Windows ML helper → filename-independent cat retrieval using the public Microsoft kitten fixture and pinned, hash-verified ONNX models. No user images or cloud inference.");
                    if(args.Contains("--search-performance-qa")){
                        using(var process=Process.GetProcessById(textWorker)){
                            process.Refresh();long peak=process.PrivateMemorySize64/1048576;
                            Assert(process.WaitForExit(37000),"Inference worker did not exit after its idle timeout.");
                            report.Add("PASS: own model process exited after the idle timeout ("+peak+" MiB private at the end of active inference).");
                        }
                    }
                }
                using(var waiting=new FileSearchIndex(indexFolder+"-waiting",Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Iris.SearchHost.exe"),()=>false,false,models)){
                    waiting.Configure(new[]{folder},true);var pending=waiting.Refresh(CancellationToken.None);
                    for(int i=0;i<200&&waiting.Count==0;i++)await Task.Delay(10);
                    Assert(waiting.Scanning&&waiting.ImageCount==0,"Idle/game pause fixture did not hold image analysis.");
                    waiting.Configure(new[]{other},false);await pending;await waiting.Refresh(CancellationToken.None);
                    Assert(waiting.Count==1&&waiting.Names("Play",10).Count==0,"Reconfiguring an active scan retained removed-root results.");
                }
                report.Add("PASS: blocked image analysis resumes configuration changes without running inference; removed roots stay excluded during an active scan.");
            }
        }
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool MoveFile(string from,string to);

        static async Task VerifyLongRename(FileSearchIndex index,string folder,int scans,List<string> report){
            string shortName="Watcher-before-rename.txt", restoredName="Watcher-after-rename.txt";
            string longName="Watcher-long-"+new string('x',Math.Max(30,270-folder.Length))+".txt";
            string initial=Path.Combine(folder,shortName),restored=Path.Combine(folder,restoredName);
            string longPath=folder+Path.DirectorySeparatorChar+longName;
            Assert(longPath.Length>260&&longName.Length<255,"Invalid long rename fixture.");
            var notification=new RenamedEventArgs(WatcherChangeTypes.Renamed,folder,restoredName,longName);
            bool legacyFailure=false;
            try{GC.KeepAlive(notification.OldFullPath);}catch(PathTooLongException){legacyFailure=true;}
            Assert(legacyFailure,"The fixture did not reproduce the legacy watcher exception.");

            File.WriteAllText(initial,"rename fixture");
            for(int i=0;i<100&&index.Names(shortName,5).Count==0;i++)await Task.Delay(50);
            Assert(index.Names(shortName,5).Count==1,"Watcher missed the initial rename fixture.");
            const string extended=@"\\?\";
            Assert(MoveFile(extended+initial,extended+longPath),"Long rename failed: "+Marshal.GetLastWin32Error());
            for(int i=0;i<100&&index.Names(shortName,5).Count!=0;i++)await Task.Delay(50);
            Assert(index.Names(shortName,5).Count==0,"Watcher retained the old short name after a long rename.");
            Assert(MoveFile(extended+longPath,extended+restored),"Return rename failed: "+Marshal.GetLastWin32Error());
            for(int i=0;i<100&&index.Names(restoredName,5).Count==0;i++)await Task.Delay(50);
            var hits=index.Names(restoredName,5);
            Assert(hits.Count==1&&hits[0].File.Path==restored&&index.FullScanCount==scans,
                "Watcher missed the new short name or rescanned the entire root.");
            report.Add("PASS: reproduced the legacy long-path exception and handled actual Windows renames to and from the long path without a full scan.");
        }

        static int OwnSearchWorker(string host){
            int pid=0;
            foreach(var process in Process.GetProcessesByName("Iris.SearchHost"))using(process){
                try{if(string.Equals(process.MainModule.FileName,host,StringComparison.OrdinalIgnoreCase))pid=process.Id;}
                catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
            }
            return pid;
        }
        static async Task CheckDiskIndex(string indexFolder,string folder,SearchFile[] semantic,List<string> report){
            var token=CancellationToken.None;
            string fallback=Path.Combine(indexFolder,"fallback");
            var database=new SearchDatabase(fallback);database.Initialize(token,false);
            var input=new List<SearchFile>{new SearchFile{Path=Path.Combine(folder,"Pokémon fanart.png")},new SearchFile{Path=Path.Combine(folder,"Classic Pokemon Guide.txt")},new SearchFile{Path=Path.Combine(folder,"Assassin’s save.txt")}};
            database.Store(input,0,token);
            var scope=FileSearchIndex.NormalizeRoots(new[]{folder});
            Assert(database.Names("pokemon",40,scope,token).Select(hit=>hit.Score).SequenceEqual(new[]{3.0,2.0})&&database.Names("assassins",40,scope,token).Count==1,"Native SQLite fallback altered accent or substring matching.");
            if(!Environment.GetCommandLineArgs().Contains("--search-performance-qa"))return;
            const int total=250000;string directory=Path.Combine(indexFolder,"migration"),legacy=Path.Combine(directory,"index.bin");
            var generated=Enumerable.Range(0,total).Select(i=>new SearchFile{Path=Path.Combine(folder,"Game archive and reference projects","DLC saves with long names "+i/200,"Captures and documentation reference "+i+".txt")});
            SearchCache.Write(legacy,generated.Concat(semantic));
            long legacyHeap=LegacyHeap(legacy);
            long before=GC.GetTotalMemory(true);
            var timer=Stopwatch.StartNew();
            using(var index=new FileSearchIndex(directory,"unused-qa-host",()=>false,false)){
                index.Configure(scope,false);
                await index.Load(token);
                long elapsed=timer.ElapsedMilliseconds;
                long newHeap=Math.Max(0,GC.GetTotalMemory(true)-before);
                Assert(index.Count==total+semantic.Length&&index.ImageCount==2,"Migration lost file records or image embeddings.");
                Assert(newHeap<legacyHeap/5,"Migrated catalog retained too much managed memory.");
                timer.Restart();var hits=index.Names("reference 249999",40);timer.Stop();
                Assert(hits.Single().File.Path.EndsWith("249999.txt",StringComparison.Ordinal),"Rare substring query failed in large on-disk index.");
                Assert(File.Exists(legacy),"Migration removed the previous cache.");
                report.Add("PASS: "+index.Count+" records and existing embeddings migrated. Retained managed catalog: "+(legacyHeap/1048576.0).ToString("F1",System.Globalization.CultureInfo.InvariantCulture)+" MiB before, "+(newHeap/1048576.0).ToString("F1",System.Globalization.CultureInfo.InvariantCulture)+" MiB after. Migration "+elapsed+" ms; rare name query "+timer.ElapsedMilliseconds+" ms.");
            }
            using(var reopened=new FileSearchIndex(directory,"unused-qa-host",()=>false,false)){
                reopened.Configure(scope,false);await reopened.Load(token);Assert(reopened.Count==total+semantic.Length&&reopened.ImageCount==2,"Reopening the converted index altered counters.");
            }
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static long LegacyHeap(string path){
            long before=GC.GetTotalMemory(true);
            var files=new ConcurrentDictionary<string,SearchFile>(SearchCache.Read(path).GroupBy(f=>f.Path,StringComparer.OrdinalIgnoreCase).Select(g=>new KeyValuePair<string,SearchFile>(g.Key,g.First())),StringComparer.OrdinalIgnoreCase);
            long used=GC.GetTotalMemory(true)-before;GC.KeepAlive(files);return used;
        }
    }
    public sealed partial class NotchWindow {
        internal void VerifyIdlePlayer(List<string> report){
            SetReducedMotion(false);CloseNotch(true);StepPlayer(1.0/60);
            bool active=true;for(int i=0;i<90;i++)active=StepPlayer(1.0/60);
            SearchQa.Assert(!active&&!playerTimer.IsEnabled,"Settled player still requests render ticks.");
            OpenVolume();SearchQa.Assert(StepPlayer(1.0/60),"Volume animation does not request a frame after input.");
            report.Add("PASS: settled player goes idle; volume input immediately restarts spring motion.");
        }
        internal void VerifyHeadlessMedia(List<string> report){
            SwitchPage("Musik",false);Open();
            VerifyImmediatePlaybackToggle(report);
            VerifyMediaInteraction(report);
            audioSnapshot=MixerFixture();SwitchPage("Mixer",false);
            SearchQa.Assert(mixerViews.Count==audioSnapshot.Length,"Opening the mixer did not show the latest audio snapshot.");
            report.Add("PASS: mixer builds current source rows on entry after deferring its hidden view updates.");
        }
        internal void VerifySearchHeadless(List<string> report){
            VerifySearchRefreshStability(report);
            uiMotion.PauseAutomatic();SetReducedMotion(true);Open();SwitchPage("Suche",false);SetQuickBar(true);
            double ordinaryDepth=surface.Depth;searchInput.Text="photo";ArrangeSearchQa();SearchQa.Assert(surface.Depth==ordinaryDepth+SearchExtraHeight&&searchScroll.ActualHeight>150&&surface.Depth<SceneHeight,"Typing did not expand the result viewport within the notch host.");
            var clockAnchor=musicDate.TranslatePoint(new Point(),canvas);searchInput.Clear();SearchQa.Assert(surface.Depth==ordinaryDepth,"Clearing search did not restore the ordinary size.");
            searchInput.Text="photo";prefs.ReduceMotion=false;searchInput.Clear();AdvanceSearchSize(1.0/60);double visibleGrowth=searchGrowth,visibleVelocity=searchGrowthVelocity;searchInput.Text="photo";
            SearchQa.Assert(searchGrowth==visibleGrowth&&searchGrowthVelocity==visibleVelocity&&searchGrowthTarget==SearchExtraHeight,"A quick search-size reversal jumped or lost velocity.");for(int i=0;i<180;i++)AdvanceSearchSize(1.0/60);SearchQa.Assert(SearchSizeSettled(),"Search-size spring did not settle.");
            SetReducedMotion(true);ArrangeSearchQa();SearchQa.Assert((musicDate.TranslatePoint(new Point(),canvas)-clockAnchor).Length<.01,"Search expansion moved the header clock.");
            SearchQa.Assert(Pages().Contains("Suche")&&navLabels.ContainsKey("Suche")&&nav.Children.Count==Pages().Count+2,"Search navigation missing or Settings no longer last.");
            var names=new[]{"Photo 2026.jpg","Notes.txt","Landscape.png","Music.flac","Screenshot.png","Sketch.jpg","Album.png"};var hits=names.Select((name,i)=>new SearchHit{File=new SearchFile{Path=System.IO.Path.Combine(root,"Data-qa",name)},Score=8-i}).ToList();
            ShowSearchHits(hits);uiMotion.SnapAll();ArrangeSearchQa();
            var first=searchRows.Children.Cast<Button>().First();SearchQa.Assert(first.FontFamily.Source=="Segoe UI"&&searchInput.FontSize==12,"Search typography differs from Iris.");
            var snapshots=new List<BitmapSource>();snapshots.Add(RenderSearchQa());
            prefs.ReduceMotion=false;ShowSearchHits(new List<SearchHit>{hits[2],hits[0]});uiMotion.Advance(1.0/60);ArrangeSearchQa();snapshots.Add(RenderSearchQa());
            SearchQa.Assert(searchResultsMotion.Count>=2&&searchRows.Children.Cast<Button>().Any(b=>b.Opacity>0&&b.Opacity<1),"No rendered result transition.");
            ShowSearchHits(new List<SearchHit>{hits[0],hits[3]});for(int i=0;i<160;i++)uiMotion.Advance(1.0/60);ArrangeSearchQa();snapshots.Add(RenderSearchQa());
            SearchQa.Assert(searchResultsMotion.Count==2&&uiMotion.ActiveCount==0,"Search animation did not settle and release its clock.");
            prefs.ReduceMotion=true;ShowSearchHits(hits);SearchQa.Assert(searchResultsMotion.Count==hits.Count&&uiMotion.ActiveCount==0,"Reduced motion left search animation active.");
            SwitchPage("Timer",false);SearchQa.Assert(searchGrowth==0&&surface.Depth==ordinaryDepth,"Leaving Search did not restore the ordinary notch size.");SwitchPage("Suche",false);SearchQa.Assert(searchGrowth==SearchExtraHeight,"Returning to a nonempty search did not restore the larger view.");
            foreach(string lang in new[]{"de","en"}){
                L.Set(lang);SearchQa.Assert(L.T("Suche")== (lang=="en"?"Search":"Suche"),"Search category not localized.");
                ShowSettings();settingsSection="Suche";RenderSettingsSection();uiMotion.SnapAll();var shell=(FrameworkElement)settings.Content;shell.Measure(new Size(654,506));shell.Arrange(new Rect(0,0,654,506));shell.UpdateLayout();
                SearchQa.Assert(settingsTabs.Count==11&&new WindowInteropHelper(settings).Handle==IntPtr.Zero,"Settings created a native window or lost a category.");
                SearchQa.Assert(!Descendants<Button>(settingsPages.Current).Any(b=>Convert.ToString(b.Content)==L.T("Ordner hinzufügen")),"Search still requires folder selection.");
                var searchPosition=settingsTabs["Suche"].TranslatePoint(new Point(),shell);var aboutPosition=settingsTabs["Über Iris"].TranslatePoint(new Point(),shell);SearchQa.Assert(searchPosition.Y+settingsTabs["Suche"].ActualHeight<aboutPosition.Y,"Search category overlaps About.");
                var settingsBitmap=new RenderTargetBitmap(654,506,96,96,PixelFormats.Pbgra32);settingsBitmap.Render(shell);
                settingsMayClose=true;settings.Close();settings=null;
            }
            searchSettingsStatus=null;
            SearchQa.Assert(snapshots.All(s=>s.PixelWidth==2560&&s.PixelHeight==1440),"Offscreen QA resolution wrong.");
            if(Environment.GetCommandLineArgs().Contains("--search-render-qa")){
                var visual=new DrawingVisual();using(var dc=visual.RenderOpen())for(int i=0;i<snapshots.Count;i++)dc.DrawImage(new CroppedBitmap(snapshots[i],new Int32Rect(990,0,580,320)),new Rect(i*580,0,580,320));
                var strip=new RenderTargetBitmap(1740,320,96,96,PixelFormats.Pbgra32);strip.Render(visual);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(strip));
                using(var stream=new MemoryStream()){png.Save(stream);using(var output=new StreamWriter(Console.OpenStandardOutput()))output.Write(Convert.ToBase64String(stream.ToArray()));}
            }
            report.Add("PASS: actual WPF enlarged search/navigation/settings rendered in memory at 2560x1440; typing/clearing/tab restoration, preserved reversal velocity, fixed clock, result blur/fade, settled/reduced motion and DE/EN without required folder selection. No native window or focus test.");
        }
        void VerifySearchRefreshStability(List<string> report){
            uiMotion.PauseAutomatic();SetReducedMotion(true);Open();SwitchPage("Suche",false);SetQuickBar(true);
            bool originalImages=prefs.SearchImages;prefs.SearchImages=true;int names=0;
            var lexical=Enumerable.Range(0,2).Select(i=>new SearchHit{File=new SearchFile{Path=System.IO.Path.Combine(root,"Data-qa","devil-may-"+i+".png")}}).ToList();
            var complete=lexical.Concat(Enumerable.Range(0,30).Select(i=>new SearchHit{File=new SearchFile{Path=System.IO.Path.Combine(root,"Data-qa","visual-"+i+".png")},Visual=true})).ToList();
            var requests=new List<TaskCompletionSource<List<SearchHit>>>();
            searchQaNames=q=>{Interlocked.Increment(ref names);return q=="new query"?lexical.Take(1).ToList():lexical;};
            searchQaFull=(q,t)=>{var pending=new TaskCompletionSource<List<SearchHit>>(TaskCreationOptions.RunContinuationsAsynchronously);requests.Add(pending);return pending.Task;};
            searchInput.Text="devil may";PumpSearchQa(()=>requests.Count==1&&searchHits.Count==2);
            int generation=searchGeneration;
            for(int i=0;i<25;i++)QueueSearchIndexUpdate();PumpSearchQa(()=>searchRefreshRequested);
            SearchQa.Assert(searchGeneration==generation&&requests.Count==1,"Index notifications canceled or duplicated an in-flight query.");
            requests[0].SetResult(complete);PumpSearchQa(()=>requests.Count==2);uiMotion.SnapAll();ArrangeSearchQa();
            SearchQa.Assert(searchHits.Count==32&&names==1,"A background refresh replaced semantic results with filename-only results.");
            searchSelected=10;searchScroll.ScrollToVerticalOffset(224);ArrangeSearchQa();PumpSearchQa(()=>searchScroll.VerticalOffset>200);
            string anchor=searchHits[6].File.Path,selected=searchHits[10].File.Path;
            var anchorButton=searchRows.Children.Cast<Button>().First(b=>Convert.ToString(b.ToolTip)==anchor);double before=anchorButton.TranslatePoint(new Point(),searchScroll).Y;
            prefs.ReduceMotion=false;
            var inserted=new[]{new SearchHit{File=new SearchFile{Path=System.IO.Path.Combine(root,"Data-qa","insert-a.png")}},new SearchHit{File=new SearchFile{Path=System.IO.Path.Combine(root,"Data-qa","insert-b.png")}}}.Concat(complete.Take(30)).ToList();
            requests[1].SetResult(inserted);PumpSearchQa(()=>!searchQueryRunning);ArrangeSearchQa();
            SearchQa.Assert(searchHits[searchSelected].File.Path==selected&&Math.Abs(anchorButton.TranslatePoint(new Point(),searchScroll).Y-before)<.1,"Background result insertion moved the visible anchor or keyboard selection.");
            for(int i=0;i<12;i++){uiMotion.Advance(1.0/60);ArrangeSearchQa();SearchQa.Assert(Math.Abs(anchorButton.TranslatePoint(new Point(),searchScroll).Y-before)<.1,"Animated result insertion displaced the scrolled anchor.");}
            uiMotion.SnapAll();prefs.ReduceMotion=false;double offset=searchScroll.DisplayOffset;ShowSearchHits(inserted.ToList(),true);
            SearchQa.Assert(uiMotion.ActiveCount==0&&searchScroll.DisplayOffset==offset,"Identical results restarted motion or reset scrolling.");
            RefreshSearchResults();PumpSearchQa(()=>requests.Count==3);var oldWork=searchWork;searchInput.Text="new query";PumpSearchQa(()=>requests.Count==4);
            requests[2].SetResult(complete);PumpSearchQa(()=>oldWork.IsCompleted);SearchQa.Assert(searchHits.Count==1&&searchInput.Text=="new query","A stale background reply overwrote a newly typed query.");
            requests[3].SetResult(lexical.Take(1).ToList());PumpSearchQa(()=>!searchQueryRunning);
            ShowSearchHits(complete);uiMotion.SnapAll();ArrangeSearchQa();var firstRow=searchRows.Children.Cast<Button>().First(b=>Convert.ToString(b.ToolTip)==lexical[0].File.Path);double firstY=firstRow.TranslatePoint(new Point(),searchScroll).Y;
            ShowSearchHits(lexical);double height=searchRows.Height;
            for(int i=0;i<180;i++){uiMotion.Advance(1.0/60);SearchQa.Assert(searchRows.Height==height,"Retiring rows changed scroll extent.");}
            SearchQa.Assert(searchResultsMotion.Count==2&&height==72,"Retiring search rows did not settle independently of the viewport.");
            ArrangeSearchQa();SearchQa.Assert(Math.Abs(firstRow.TranslatePoint(new Point(),searchScroll).Y-firstY)<.1,"A short result list became vertically centered instead of staying below the search field.");
            SetReducedMotion(true);ShowSearchHits(complete);ShowSearchHits(lexical);SearchQa.Assert(searchResultsMotion.Count==2,"Reduced motion retained invisible result rows.");
            searchQaNames=null;searchQaFull=null;searchInput.Clear();CancelSearchQuery();prefs.SearchImages=originalImages;
            report.Add("PASS: actual asynchronous WPF query pipeline coalesces index bursts, retains full results and scroll/selection anchors, ignores stale replies, skips unchanged animation and retires rows without changing scroll extent (video regression).");
        }
        void PumpSearchQa(Func<bool> ready){
            if(ready())return;var frame=new DispatcherFrame();var clock=Stopwatch.StartNew();var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(5)};
            timer.Tick+=delegate{if(ready()||clock.ElapsedMilliseconds>4000)frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);timer.Stop();SearchQa.Assert(ready(),"Timed out waiting for asynchronous search QA.");
        }
        void ArrangeSearchQa(){var content=(FrameworkElement)Content;content.Measure(new Size(SceneWidth,SceneHeight));content.Arrange(new Rect(0,0,SceneWidth,SceneHeight));content.UpdateLayout();}
        BitmapSource RenderSearchQa(){
            ArrangeSearchQa();var drawing=new DrawingVisual();using(var dc=drawing.RenderOpen()){dc.DrawRectangle(Brushes.Black,null,new Rect(0,0,2560,1440));dc.DrawRectangle(new VisualBrush((Visual)Content){Stretch=Stretch.None,AlignmentX=AlignmentX.Left,AlignmentY=AlignmentY.Top,ViewboxUnits=BrushMappingMode.Absolute,Viewbox=new Rect(0,0,SceneWidth,SceneHeight)},null,new Rect((2560-SceneWidth)/2,0,SceneWidth,SceneHeight));}
            var bitmap=new RenderTargetBitmap(2560,1440,96,96,PixelFormats.Pbgra32);bitmap.Render(drawing);bitmap.Freeze();return bitmap;
        }
    }
}
