using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Iris {
    // Stable rows retain their visible position and velocity across incremental results.
    internal sealed class SearchResultMotion : IUiMotion {
        internal sealed class Row {
            internal string Key;internal Button Button;internal FrameworkElement Content;
            internal TranslateTransform Move=new TranslateTransform();internal ScaleTransform Scale=new ScaleTransform();
            internal BlurEffect Blur=new BlurEffect{RenderingBias=RenderingBias.Quality};
            internal double Y,VY,Alpha,VA,TargetY,TargetAlpha,Radius=3,VR;
        }
        readonly UiMotionClock clock;readonly Canvas panel;
        readonly Dictionary<string,Row> rows=new Dictionary<string,Row>(StringComparer.OrdinalIgnoreCase);
        readonly Func<SearchHit,Button> make;
        internal int Count {get{return rows.Count;}}
        internal SearchResultMotion(UiMotionClock clock,Canvas panel,Func<SearchHit,Button> make){this.clock=clock;this.panel=panel;this.make=make;clock.Register(this);}
        internal void Set(List<SearchHit> hits,double scrollAdjustment=0){
            foreach(var row in rows.Values){row.Y+=scrollAdjustment;row.TargetAlpha=0;row.Button.IsHitTestVisible=false;}
            panel.Height=hits.Count*36;
            for(int i=0;i<hits.Count;i++){
                var hit=hits[i];Row row;string key=hit.File.Path;
                if(!rows.TryGetValue(key,out row)){
                    var button=make(hit);var content=(FrameworkElement)button.Content;
                    row=new Row{Key=key,Button=button,Content=content,Y=i*36+5};
                    // Keep button hit geometry fixed; move the row body with a separate outer transform.
                    button.RenderTransform=row.Move;content.RenderTransform=row.Scale;content.RenderTransformOrigin=new Point(.5,.5);
                    panel.Children.Add(button);rows.Add(key,row);
                    button.Opacity=0;row.Scale.ScaleX=row.Scale.ScaleY=.96;row.Blur.Radius=3;content.Effect=row.Blur;row.Move.Y=row.Y;
                }
                row.TargetY=i*36;row.TargetAlpha=1;row.Button.IsHitTestVisible=true;
            }
            PaintRows();clock.Wake(this);
        }
        public bool Step(double dt,bool animate){
            bool active=false;
            foreach(var row in rows.Values.ToArray()){
                if(animate){PlayerSpring.Step(ref row.Y,ref row.VY,row.TargetY,dt,.28,1);PlayerSpring.Step(ref row.Alpha,ref row.VA,row.TargetAlpha,dt,.21,1);PlayerSpring.Step(ref row.Radius,ref row.VR,row.TargetAlpha==1?0:3,dt,.22,1);}
                else{row.Y=row.TargetY;row.Alpha=row.TargetAlpha;row.Radius=0;row.VY=row.VA=row.VR=0;}
                bool moving=animate&&(Math.Abs(row.Y-row.TargetY)>.02||Math.Abs(row.VY)>.05||Math.Abs(row.Alpha-row.TargetAlpha)>.001||Math.Abs(row.VA)>.01||Math.Abs(row.Radius-(row.TargetAlpha==1?0:3))>.02||Math.Abs(row.VR)>.03);
                if(!moving&&row.TargetAlpha==0){panel.Children.Remove(row.Button);rows.Remove(row.Key);}else active|=moving;
            }
            PaintRows();
            return active;
        }
        void PaintRows(){foreach(var row in rows.Values){row.Move.Y=row.Y;row.Button.Opacity=Math.Max(0,Math.Min(1,row.Alpha));row.Scale.ScaleX=row.Scale.ScaleY=.96+.04*row.Alpha;row.Blur.Radius=Math.Max(0,row.Radius);row.Content.Effect=row.Radius>.03?row.Blur:null;}}
        public void Snap(){Step(0,false);}
    }
    internal sealed class SearchFocusMotion : IUiMotion {
        readonly UiMotionClock clock;readonly Border shell;readonly SolidColorBrush fill=new SolidColorBrush();
        readonly ScaleTransform scale=new ScaleTransform(1,1);
        double value,velocity;bool focused;
        internal SearchFocusMotion(UiMotionClock clock,Border shell,TextBox input){
            this.clock=clock;this.shell=shell;shell.Background=fill;shell.RenderTransform=scale;shell.RenderTransformOrigin=new Point(.5,.5);clock.Register(this);Snap();
            input.GotKeyboardFocus+=delegate{focused=true;clock.Wake(this);};input.LostKeyboardFocus+=delegate{focused=false;clock.Wake(this);};
        }
        public bool Step(double dt,bool animate){if(animate)PlayerSpring.Step(ref value,ref velocity,focused?1:0,dt,.24,1);else{value=focused?1:0;velocity=0;}double v=Math.Max(0,Math.Min(1,value));byte shade=(byte)(24+12*v);fill.Color=Color.FromRgb(shade,shade,(byte)(shade+1));scale.ScaleX=scale.ScaleY=1+.008*value;return Math.Abs(value-(focused?1:0))>.001||Math.Abs(velocity)>.01;}
        public void Snap(){Step(0,false);}
    }
    public sealed partial class NotchWindow {
        Grid searchPage;
        TextBox searchInput;
        TextBlock searchPlaceholder,searchHint,searchSettingsStatus;
        Canvas searchRows;
        MixerScroll searchScroll;
        MixerEdgeFade searchEdges;
        SearchResultMotion searchResultsMotion;
        FileSearchIndex fileSearch;
        CancellationTokenSource searchQuery,searchDownload;
        List<SearchHit> searchHits=new List<SearchHit>();
        int searchGeneration,searchSelected=-1;
        bool searchBusy;
        bool searchQueryRunning,searchRefreshRequested;
        int searchIndexNotification;
        Task searchWork=Task.FromResult(0);
        Func<string,List<SearchHit>> searchQaNames;
        Func<string,CancellationToken,Task<List<SearchHit>>> searchQaFull;
        string[] searchRoots=new string[0];
        DateTime nextSearchDrives;
        bool searchDrivesBusy;
        const double SearchExtraHeight=104;
        double searchGrowth,searchGrowthVelocity,searchGrowthTarget;
        volatile bool searchAnalysisAllowed;
        string searchFailure="";
        readonly Dictionary<string,BitmapSource> searchThumbnails=new Dictionary<string,BitmapSource>(StringComparer.OrdinalIgnoreCase);
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<Button,UiSelectionMotion> searchChoices=new System.Runtime.CompilerServices.ConditionalWeakTable<Button,UiSelectionMotion>();
        string SearchDirectory {get{return System.IO.Path.Combine(root,dataFolder,"Search");}}
        bool SearchEditing(){return page=="Suche"&&searchInput!=null&&searchInput.IsKeyboardFocusWithin;}
        async Task RefreshSearchDrives(){
            if(uiTesting||fileSearch==null||searchDrivesBusy)return;searchDrivesBusy=true;
            try{var roots=await Task.Run(()=>SearchDrives.Read());if(shuttingDown)return;if(!roots.SequenceEqual(searchRoots,StringComparer.OrdinalIgnoreCase)||nextSearchDrives==DateTime.MinValue){searchRoots=roots;fileSearch.Configure(roots,prefs.SearchImages);}nextSearchDrives=DateTime.UtcNow.AddSeconds(15);UpdateSearchStatus();}
            finally{searchDrivesBusy=false;}
        }
        async void PollSearchDrives(){try{await RefreshSearchDrives();}catch(Exception){nextSearchDrives=DateTime.UtcNow.AddSeconds(15);}}
        void RefreshSearchSize(){
            double wanted=isOpen&&page=="Suche"&&searchInput!=null&&searchInput.Text.Trim().Length>0?SearchExtraHeight:0;
            if(searchGrowthTarget==wanted)return;searchGrowthTarget=wanted;if(!MotionEnabled())SnapSearchSize();
            LayoutExpanded();if(isOpen)AnimateSurface(lyricsVisible?OpenSpan+344:OpenSpan,ExpandedDepth(),true);else if(MotionEnabled())StartMorph();
        }
        void PaintSearchSize(){
            double growth=Math.Max(0,searchGrowth);expanded.Height=184+growth;((Grid)expanded.Child).RowDefinitions[1].Height=new GridLength(94+growth);pageStrip.Height=148+growth;if(searchPage!=null)searchPage.Height=148+growth;
        }
        void AdvanceSearchSize(double dt){PlayerSpring.Step(ref searchGrowth,ref searchGrowthVelocity,searchGrowthTarget,dt,.34,1);PaintSearchSize();}
        bool SearchSizeSettled(){return Math.Abs(searchGrowth-searchGrowthTarget)<.02&&Math.Abs(searchGrowthVelocity)<.05;}
        void SnapSearchSize(){searchGrowth=searchGrowthTarget;searchGrowthVelocity=0;PaintSearchSize();}

        Grid BuildSearch(){
            var page=new Grid{Width=438,Height=148};
            var layout=new Grid{Margin=new Thickness(34,32,30,8)};page.Children.Add(layout);
            layout.RowDefinitions.Add(new RowDefinition{Height=new GridLength(29)});layout.RowDefinitions.Add(new RowDefinition());layout.RowDefinitions.Add(new RowDefinition{Height=new GridLength(16)});
            var field=new Border{CornerRadius=new CornerRadius(12)};layout.Children.Add(field);
            var content=new Grid();field.Child=content;content.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(29)});content.ColumnDefinitions.Add(new ColumnDefinition());content.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(27)});
            var magnifier=new DesignSymbol("search",muted){Width=14,Height=14,VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};content.Children.Add(magnifier);
            var inputArea=new Grid();Grid.SetColumn(inputArea,1);content.Children.Add(inputArea);
            searchPlaceholder=Text(L.T("Dateien und Bildmotive suchen"),12,muted);searchPlaceholder.VerticalAlignment=VerticalAlignment.Center;searchPlaceholder.IsHitTestVisible=false;inputArea.Children.Add(searchPlaceholder);
            searchInput=new TextBox{Background=Brushes.Transparent,Foreground=ink,CaretBrush=Brushes.White,BorderThickness=new Thickness(0),FontFamily=new FontFamily("Segoe UI"),FontSize=12,Padding=new Thickness(0,4,0,3),VerticalContentAlignment=VerticalAlignment.Center,MaxLength=256};
            AutomationProperties.SetName(searchInput,L.T("Dateien und Bildmotive suchen"));inputArea.Children.Add(searchInput);
            var clear=Btn(Glyph("\uE711",10,muted),delegate{searchInput.Clear();searchInput.Focus();});clear.Width=24;clear.Height=25;clear.Padding=new Thickness(0);clear.Background=Brushes.Transparent;clear.ToolTip=L.T("Suche leeren");AutomationProperties.SetName(clear,L.T("Suche leeren"));Grid.SetColumn(clear,2);content.Children.Add(clear);
            new SearchFocusMotion(uiMotion,field,searchInput);
            searchRows=new Canvas{Height=0,Width=374,VerticalAlignment=VerticalAlignment.Top,HorizontalAlignment=HorizontalAlignment.Left};searchResultsMotion=new SearchResultMotion(uiMotion,searchRows,CreateSearchResult);
            searchScroll=new MixerScroll(uiMotion){Content=searchRows,VerticalContentAlignment=VerticalAlignment.Top,HorizontalContentAlignment=HorizontalAlignment.Left,VerticalScrollBarVisibility=ScrollBarVisibility.Hidden,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Margin=new Thickness(0,3,0,0)};Grid.SetRow(searchScroll,1);layout.Children.Add(searchScroll);searchEdges=new MixerEdgeFade(searchScroll,searchRows);
            var footer=new Grid();Grid.SetRow(footer,2);layout.Children.Add(footer);footer.ColumnDefinitions.Add(new ColumnDefinition());footer.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            searchHint=Text("",10,muted);searchHint.TextTrimming=TextTrimming.CharacterEllipsis;searchHint.VerticalAlignment=VerticalAlignment.Center;footer.Children.Add(searchHint);
            searchInput.TextChanged+=delegate{searchPlaceholder.Visibility=searchInput.Text.Length==0?Visibility.Visible:Visibility.Collapsed;clear.Visibility=searchInput.Text.Length==0?Visibility.Hidden:Visibility.Visible;SearchTextChanged();};clear.Visibility=Visibility.Hidden;
            searchInput.GotKeyboardFocus+=delegate{editorFocused=true;if(collapse!=null)collapse.Stop();};searchInput.LostKeyboardFocus+=delegate{editorFocused=false;};
            searchInput.PreviewKeyDown+=SearchKeyDown;UpdateSearchStatus();return page;
        }
        async void SetupFileSearch(){
            if(fileSearch!=null||uiTesting)return;
            fileSearch=new FileSearchIndex(SearchDirectory,System.IO.Path.Combine(root,"Iris.SearchHost.exe"),()=>searchAnalysisAllowed);
            fileSearch.Changed=QueueSearchIndexUpdate;
            try{await fileSearch.Load(CancellationToken.None);if(shuttingDown)return;await RefreshSearchDrives();UpdateSearchStatus();}
            catch(Exception){searchFailure=L.T("Suchindex konnte nicht geladen werden");UpdateSearchStatus();}
        }
        void RefreshSearchAnalysisPermission(){searchAnalysisAllowed=!shuttingDown&&!gamingVisible&&!designFullscreen&&InputIdle.Seconds()>=7;if(fileSearch!=null&&DateTime.UtcNow>=nextSearchDrives&&!searchDrivesBusy)PollSearchDrives();}
        void OpenSearch(){SwitchPage("Suche",true);SearchTextChanged();if(!uiTesting)Dispatcher.BeginInvoke(new Action(delegate{if(page=="Suche"&&isOpen){Activate();searchInput.Focus();}}),System.Windows.Threading.DispatcherPriority.Input);}
        void ShowSearchSettings(){ShowSettings();settingsSection="Suche";RenderSettingsSection();}
        void CancelSearchQuery(){searchGeneration++;searchBusy=false;searchQueryRunning=false;searchRefreshRequested=false;if(searchQuery!=null){searchQuery.Cancel();searchQuery.Dispose();searchQuery=null;}}
        void QueueSearchIndexUpdate(){
            if(shuttingDown||Interlocked.Exchange(ref searchIndexNotification,1)!=0)return;
            Dispatcher.BeginInvoke(new Action(delegate{Interlocked.Exchange(ref searchIndexNotification,0);if(!shuttingDown){UpdateSearchStatus();RefreshSearchResults();}}),System.Windows.Threading.DispatcherPriority.Background);
        }
        void RefreshSearchResults(){
            if(!isOpen||page!="Suche"||searchInput.Text.Trim().Length==0||searchQuery==null)return;
            if(searchQueryRunning){searchRefreshRequested=true;return;}
            searchRefreshRequested=false;searchWork=RunSearchRequest(searchInput.Text.Trim(),false,searchGeneration,searchQuery.Token);
        }
        void QueueSearchResultRefresh(){Dispatcher.BeginInvoke(new Action(RefreshSearchResults),System.Windows.Threading.DispatcherPriority.Background);}
        void SearchTextChanged(){
            CancelSearchQuery();RefreshSearchSize();searchFailure="";searchSelected=-1;string query=searchInput.Text.Trim();
            searchScroll.ScrollToTop();
            if(query.Length==0){ShowSearchHits(new List<SearchHit>());return;}
            if(fileSearch==null&&!(uiTesting&&searchQaNames!=null)){UpdateSearchStatus();return;}
            var request=searchQuery=new CancellationTokenSource();var token=request.Token;int generation=searchGeneration;
            searchWork=RunSearchRequest(query,true,generation,token);
        }
        async Task RunSearchRequest(string query,bool typed,int generation,CancellationToken token){
            searchQueryRunning=true;
            try{
                bool semantic=prefs.SearchImages&&query.Length>=3&&(uiTesting&&searchQaFull!=null||fileSearch!=null&&fileSearch.ImageCount>0);
                if(typed||!semantic){
                    // Only a new query publishes the immediate filename-only list.
                    var names=await Task.Run(()=>uiTesting&&searchQaNames!=null?searchQaNames(query):fileSearch.Names(query,40),token);
                    if(generation!=searchGeneration||shuttingDown)return;ShowSearchHits(names,!typed);
                }
                if(!semantic)return;
                if(typed){searchBusy=true;UpdateSearchStatus();await Task.Delay(100,token);}
                var hits=uiTesting&&searchQaFull!=null?await searchQaFull(query,token):await Task.Run(()=>fileSearch.Search(query,token),token);
                if(generation!=searchGeneration||shuttingDown)return;ShowSearchHits(hits,true);searchFailure="";
            }catch(OperationCanceledException){}catch(Exception){if(generation==searchGeneration&&!shuttingDown){searchFailure=L.T("Bildsuche nicht verfügbar · Dateisuche bleibt aktiv");UpdateSearchStatus();}}
            finally{if(generation==searchGeneration&&!shuttingDown){searchQueryRunning=false;searchBusy=false;UpdateSearchStatus();if(searchRefreshRequested)QueueSearchResultRefresh();}}
        }
        void ShowSearchHits(List<SearchHit> hits,bool preserveView=false){
            bool same=hits.Count==searchHits.Count&&hits.Select(h=>h.File.Path).SequenceEqual(searchHits.Select(h=>h.File.Path),StringComparer.OrdinalIgnoreCase);
            int previousSelected=searchSelected;
            string selected=preserveView&&searchSelected>=0&&searchSelected<searchHits.Count?searchHits[searchSelected].File.Path:null;
            double previousOffset=searchScroll.DisplayOffset,desiredOffset=previousOffset;
            if(preserveView&&previousOffset>.01&&searchHits.Count>0){
                int anchor=Math.Min(searchHits.Count-1,(int)(previousOffset/36));string key=searchHits[anchor].File.Path;
                int next=hits.FindIndex(h=>string.Equals(h.File.Path,key,StringComparison.OrdinalIgnoreCase));if(next>=0)desiredOffset=next*36+(previousOffset-anchor*36);
            }
            desiredOffset=Math.Max(0,Math.Min(desiredOffset,Math.Max(0,hits.Count*36-searchScroll.ViewportHeight)));
            searchHits=hits;searchSelected=selected==null?Math.Min(searchSelected,hits.Count-1):hits.FindIndex(h=>string.Equals(h.File.Path,selected,StringComparison.OrdinalIgnoreCase));
            if(!same){
                searchResultsMotion.Set(hits,preserveView?desiredOffset-previousOffset:0);
                searchScroll.UpdateLayout();searchScroll.ScrollToVerticalOffset(preserveView?desiredOffset:0);
            }
            foreach(Button button in searchRows.Children){var hit=hits.FirstOrDefault(h=>h.File.Path==Convert.ToString(button.ToolTip));if(hit!=null&&Convert.ToInt64(button.Tag)!=hit.File.Modified){button.Tag=hit.File.Modified;LoadSearchThumbnail((Image)((Grid)button.Content).Children[0],hit.File);}}
            if(!same||previousSelected!=searchSelected)UpdateSearchSelection();if(searchEdges!=null)searchEdges.Update();UpdateSearchStatus();
        }
        void UpdateSearchStatus(){
            if(searchHint==null)return;
            string text;
            if(searchFailure.Length>0)text=searchFailure;
            else if(fileSearch==null||fileSearch.Count==0)text=searchRoots.Length==0?L.T("Laufwerke werden automatisch erfasst …"):fileSearch!=null&&fileSearch.Scanning?L.T("Dateien werden erfasst …"):L.T("Noch keine Dateien im Suchindex");
            else if(searchInput!=null&&searchInput.Text.Trim().Length>0)text=searchHits.Count==0?L.T("Keine Treffer im bisherigen Index"):searchHits.Count+L.T(" Treffer · ↑ ↓ auswählen · Enter öffnen");
            else text=fileSearch.Count+L.T(" Dateien · ")+fileSearch.ImageCount+L.T(" Bilder analysiert");
            if(searchBusy&&searchFailure.Length==0)text=L.T("Bildmotive werden gesucht …");searchHint.Text=text;searchHint.ToolTip=text;
            if(searchSettingsStatus!=null){string status=fileSearch==null?L.T("Suchindex wird vorbereitet …"):fileSearch.Count+L.T(" Dateien · ")+fileSearch.ImageCount+L.T(" Bilder analysiert");if(fileSearch!=null&&fileSearch.Scanning)status+="\n"+L.T("Erfassung läuft · Bildanalyse wartet bei Spielen oder aktiver Nutzung");if(fileSearch!=null&&fileSearch.Skipped>0)status+="\n"+fileSearch.Skipped+L.T(" nicht zugängliche oder ausgelassene Einträge");if(fileSearch!=null&&(fileSearch.Error.Length>0||fileSearch.FailedImages>0))status+="\n"+L.T("Einige Inhalte konnten nicht analysiert werden. Du kannst die Erfassung erneut starten.");if(searchFailure.Length>0)status+="\n"+searchFailure;searchSettingsStatus.Text=status;}
        }
        Button CreateSearchResult(SearchHit hit){
            string path=hit.File.Path;var row=new Grid{Width=346,Height=32};row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(30)});row.ColumnDefinitions.Add(new ColumnDefinition());row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(22)});
            var image=new Image{Width=25,Height=25,Stretch=Stretch.UniformToFill,VerticalAlignment=VerticalAlignment.Center,Clip=new RectangleGeometry(new Rect(0,0,25,25),4,4)};row.Children.Add(image);
            var labels=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(5,0,4,0)};Grid.SetColumn(labels,1);row.Children.Add(labels);
            var name=Text(System.IO.Path.GetFileName(path),12,ink);name.FontWeight=FontWeights.SemiBold;name.TextTrimming=TextTrimming.CharacterEllipsis;labels.Children.Add(name);
            var location=Text(System.IO.Path.GetDirectoryName(path),9,muted);location.TextTrimming=TextTrimming.CharacterEllipsis;labels.Children.Add(location);
            var reveal=Btn(new DesignSymbol("folder",muted){Width=13,Height=13},delegate{OpenSearchFile(path,true);});reveal.Width=21;reveal.Height=26;reveal.Padding=new Thickness(0);reveal.Background=Brushes.Transparent;reveal.ToolTip=L.T("Im Ordner anzeigen");AutomationProperties.SetName(reveal,L.T("Im Ordner anzeigen")+": "+System.IO.Path.GetFileName(path));Grid.SetColumn(reveal,2);row.Children.Add(reveal);
            reveal.Click+=delegate(object sender,RoutedEventArgs e){e.Handled=true;};
            var button=Btn(row,delegate{OpenSearchFile(path,false);});button.Height=36;button.Padding=new Thickness(5,0,5,0);button.Background=Brushes.Transparent;button.HorizontalContentAlignment=HorizontalAlignment.Left;button.ToolTip=path;AutomationProperties.SetName(button,System.IO.Path.GetFileName(path));
            button.Tag=hit.File.Modified;var selection=new UiSelectionMotion(button,false);uiMotion.Register(selection);searchChoices.Add(button,selection);
            LoadSearchThumbnail(image,hit.File);return button;
        }
        async void LoadSearchThumbnail(Image target,SearchFile file){
            string key=file.Path+"|"+file.Modified;target.Tag=key;BitmapSource bitmap;
            if(searchThumbnails.TryGetValue(key,out bitmap)){target.Source=bitmap;return;}
            try{
                bitmap=await Task.Run(()=>{
                    if(uiTesting)return null;
                    if(file.Image&&file.Length<=64L*1024*1024){try{using(var stream=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){var b=new BitmapImage();b.BeginInit();b.StreamSource=stream;b.DecodePixelWidth=64;b.CacheOption=BitmapCacheOption.OnLoad;b.EndInit();b.Freeze();return (BitmapSource)b;}}catch(Exception){}}
                    return NativeIcons.Get(file.Path) as BitmapSource;
                });
                if(shuttingDown||Convert.ToString(target.Tag)!=key)return;if(bitmap!=null){if(!bitmap.IsFrozen&&bitmap.CanFreeze)bitmap.Freeze();if(searchThumbnails.Count>=100)searchThumbnails.Clear();searchThumbnails[key]=bitmap;target.Source=bitmap;}
            }catch(Exception){}
        }
        void OpenSearchFile(string path,bool reveal){
            if(uiTesting)return;
            if(fileSearch==null||!fileSearch.Allowed(path)||!File.Exists(path)){searchFailure=L.T("Datei nicht mehr verfügbar");UpdateSearchStatus();return;}
            try{
                string extension=System.IO.Path.GetExtension(path).ToLowerInvariant();
                if(reveal||!new[]{".png",".jpg",".jpeg",".bmp",".gif",".webp",".tif",".tiff",".pdf",".txt",".mp3",".wav",".flac",".mp4",".mkv",".docx",".xlsx",".pptx"}.Contains(extension))Process.Start(new ProcessStartInfo("explorer.exe","/select,\""+path+"\""){UseShellExecute=true});
                else Process.Start(new ProcessStartInfo(path){UseShellExecute=true});
            }catch(Exception){searchFailure=L.T("Datei konnte nicht geöffnet werden");UpdateSearchStatus();}
        }
        void SearchKeyDown(object sender,KeyEventArgs e){
            if(e.Key==Key.Escape){searchInput.Clear();e.Handled=true;return;}
            if(e.Key==Key.Enter&&searchHits.Count>0){OpenSearchFile(searchHits[Math.Max(0,searchSelected)].File.Path,(Keyboard.Modifiers&ModifierKeys.Control)!=0);e.Handled=true;return;}
            if((e.Key==Key.Down||e.Key==Key.Up)&&searchHits.Count>0){searchSelected=Math.Max(0,Math.Min(searchHits.Count-1,searchSelected+(e.Key==Key.Down?1:-1)));searchScroll.ScrollToVerticalOffset(Math.Max(0,searchSelected*36-18));UpdateSearchSelection();e.Handled=true;}
        }
        void UpdateSearchSelection(){foreach(Button button in searchRows.Children){var selected=searchSelected>=0&&Convert.ToString(button.ToolTip)==searchHits[searchSelected].File.Path;UiSelectionMotion motion;if(searchChoices.TryGetValue(button,out motion)){motion.Select(selected);uiMotion.Wake(motion);}}}
        void DisposeFileSearch(){CancelSearchQuery();if(searchDownload!=null)searchDownload.Cancel();if(fileSearch!=null)fileSearch.Dispose();}

        void BuildSearchSettings(StackPanel panel){
            searchSettingsStatus=null;SettingsLabel(panel,L.T("Suchbereich"));
            SettingsGroup(panel,SettingsInfo(L.T("Alle lokalen Laufwerke"),L.T("Iris erfasst verfügbare Festplatten und angeschlossene USB-Laufwerke automatisch. Du musst keine Ordner auswählen.")),SettingsInfo(L.T("Aktuell erfasst"),searchRoots.Length==0?L.T("Laufwerke werden automatisch erfasst …"):string.Join("   ",searchRoots)));
            SettingsLabel(panel,L.T("Bildinhalte"));
            SettingsGroup(panel,SettingRow(L.T("Lokale Bildsuche"),L.T("Findet ähnliche Motive unabhängig vom Dateinamen"),prefs.SearchImages,SetSearchImages));
            var model=new StackPanel{Margin=new Thickness(13,9,13,10)};
            var detail=Text(L.T("Einmaliger Modell-Download: ca. 608 MB. Analyse nur bei Inaktivität und ohne erkanntes Spiel. Englische Suchbegriffe sind meist zuverlässiger; Treffer sind Ähnlichkeiten, keine garantierte Erkennung."),11,muted);detail.TextWrapping=TextWrapping.Wrap;model.Children.Add(detail);
            var download=Btn(searchDownload!=null?L.T("Modelldownload abbrechen"):SearchModels.Present(System.IO.Path.Combine(SearchDirectory,"Models"))?L.T("Suchmodell prüfen"):L.T("Suchmodell herunterladen"),InstallSearchModels);download.Margin=new Thickness(0,8,0,0);download.IsEnabled=!settingsReadOnly;model.Children.Add(download);SettingsGroup(panel,model);
            SettingsLabel(panel,L.T("Suchindex"));
            var status=new StackPanel{Margin=new Thickness(13,9,13,10)};searchSettingsStatus=Text("",11,muted);searchSettingsStatus.TextWrapping=TextWrapping.Wrap;status.Children.Add(searchSettingsStatus);
            var refresh=Btn(L.T("Dateien neu erfassen"),RefreshSearchIndex);refresh.Margin=new Thickness(0,8,0,0);refresh.IsEnabled=!uiTesting;status.Children.Add(refresh);SettingsGroup(panel,status);UpdateSearchStatus();
        }
        void SetSearchImages(bool enabled){
            if(settingsReadOnly)return;bool previous=prefs.SearchImages;prefs.SearchImages=enabled;Save();if(settingsStorageNote.Length>0){prefs.SearchImages=previous;RenderSettingsSection();return;}if(fileSearch!=null)fileSearch.Configure(searchRoots,enabled);SearchTextChanged();
        }
        async void RefreshSearchIndex(){if(fileSearch==null||uiTesting)return;try{await Task.Run(()=>fileSearch.Refresh(CancellationToken.None,false));}catch(Exception){searchFailure=L.T("Suchindex konnte nicht aktualisiert werden");UpdateSearchStatus();}}
        async void InstallSearchModels(){
            if(uiTesting||settingsReadOnly)return;if(searchDownload!=null){searchDownload.Cancel();return;}
            var download=searchDownload=new CancellationTokenSource();RenderSettingsSection();
            try{
                await SearchModels.Install(System.IO.Path.Combine(SearchDirectory,"Models"),value=>{if(!shuttingDown)Dispatcher.BeginInvoke(new Action(delegate{if(searchSettingsStatus!=null)searchSettingsStatus.Text=L.T("Suchmodell wird geladen: ")+(value*100).ToString("0")+" %";}));},download.Token);
                if(shuttingDown)return;SetSearchImages(true);
            }catch(OperationCanceledException){}catch(Exception){if(!shuttingDown){searchFailure=L.T("Modelldownload fehlgeschlagen · erneut versuchen");UpdateSearchStatus();}}
            finally{if(searchDownload==download)searchDownload=null;download.Dispose();if(!shuttingDown&&settings!=null&&settingsSection=="Suche")RenderSettingsSection();}
        }
    }
}
