using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;
using Windows.AI.MachineLearning;

namespace Iris.SearchWorker {
    // Runs without a window, on the CPU only. No network or file enumeration.
    // The parent sends explicitly selected image paths or text over redirected pipes.
    internal static class SearchHost {
        static readonly JavaScriptSerializer Json=new JavaScriptSerializer{MaxJsonLength=4*1024*1024};
        [MTAThread] static int Main(string[] args){
            if(args.Length!=1)return 2;
            try{
                var process=Process.GetCurrentProcess();process.PriorityClass=ProcessPriorityClass.BelowNormal;
                using(var engine=new ClipEngine(args[0])){
                    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true});
                    Console.SetIn(new StreamReader(Console.OpenStandardInput(),Encoding.UTF8));
                    string line;
                    while((line=Console.ReadLine())!=null){
                        try{
                            if(line.Length>32768)throw new InvalidDataException("Request too large.");
                            var request=Json.Deserialize<Dictionary<string,string>>(line);
                            if(request["kind"]=="stop")break;
                            var vector=request["kind"]=="image"?engine.Image(request["value"]):request["kind"]=="text"?engine.Text(request["value"]):null;
                            if(vector==null)throw new InvalidDataException("Unknown request.");
                            Console.WriteLine(Json.Serialize(new {vector=vector}));Console.Out.Flush();
                        }catch(Exception ex){bool fatal=ex is COMException||ex is TypeLoadException||ex is MissingMethodException||ex.Message.StartsWith("Invalid CLIP",StringComparison.Ordinal);Console.WriteLine(Json.Serialize(new {error=ex.GetType().Name+": "+ex.Message,fatal=fatal}));Console.Out.Flush();}
                    }
                }
                return 0;
            }catch(Exception ex){Console.WriteLine(Json.Serialize(new {error=ex.GetType().Name+": "+ex.Message,fatal=true}));return 1;}
        }
    }

    internal sealed class ClipEngine : IDisposable {
        [ComImport,Guid("c71e953f-37b4-4564-8658-d8396866db0d"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface INativeOptions {void SetIntraOpNumThreadsOverride(uint threads);}
        [ComImport,Guid("5da37a26-0526-414b-91e4-2a0fa3ddba40"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface INativeSpinning {void SetIntraOpThreadSpinning([MarshalAs(UnmanagedType.U1)]bool enabled);}
        readonly string folder;
        LearningModel textModel,imageModel;
        LearningModelSession textSession,imageSession;
        ClipTokenizer tokenizer;
        internal ClipEngine(string folder){this.folder=Path.GetFullPath(folder);}
        static LearningModelSession Session(LearningModel model,uint threads){
            var options=new LearningModelSessionOptions();
            // The native options avoid the default machine-wide worker pool and idle spinning.
            ((INativeOptions)(object)options).SetIntraOpNumThreadsOverride(threads);
            try{((INativeSpinning)(object)options).SetIntraOpThreadSpinning(false);}catch(InvalidCastException){}catch(COMException){}
            return new LearningModelSession(model,new LearningModelDevice(LearningModelDeviceKind.Cpu),options);
        }
        static float[] Normalize(IEnumerable<float> values){
            var v=values.ToArray();double length=Math.Sqrt(v.Sum(x=>(double)x*x));
            if(v.Length!=512||length<1e-12||double.IsNaN(length)||double.IsInfinity(length))throw new InvalidDataException("Invalid CLIP embedding.");
            for(int i=0;i<v.Length;i++)v[i]=(float)(v[i]/length);return v;
        }
        internal float[] Text(string text){
            if(text.Length>512)throw new InvalidDataException("Query too long.");
            if(textSession==null){
                ReleaseVision();
                textModel=LearningModel.LoadFromFilePath(Path.Combine(folder,"text_model.onnx"));
                textSession=Session(textModel,2);tokenizer=new ClipTokenizer(Path.Combine(folder,"tokenizer.json"));
            }
            var ids=tokenizer.Encode(text);
            var descriptor=(TensorFeatureDescriptor)textModel.InputFeatures.First(f=>f.Name=="input_ids");
            if(descriptor.Shape.Count>1&&descriptor.Shape[1]<0)ids=ids.Take(Array.IndexOf(ids,49407L)+1).ToArray();
            using(var input=TensorInt64Bit.CreateFromArray(new long[]{1,ids.Length},ids))
            using(var mask=TensorInt64Bit.CreateFromArray(new long[]{1,ids.Length},ids.Select((id,i)=>i<=Array.IndexOf(ids,49407L)?1L:0L).ToArray())){
                var binding=new LearningModelBinding(textSession);binding.Bind("input_ids",input);
                if(textModel.InputFeatures.Any(f=>f.Name=="attention_mask"))binding.Bind("attention_mask",mask);
                var result=textSession.Evaluate(binding,"text");
                using(var output=(TensorFloat)result.Outputs["text_embeds"])return Normalize(output.GetAsVectorView());
            }
        }
        internal float[] Image(string path){
            var info=new FileInfo(path);if(!info.Exists||info.Length>64L*1024*1024)throw new InvalidDataException("Image unavailable or larger than 64 MB.");
            if(imageSession==null){
                ReleaseText();
                imageModel=LearningModel.LoadFromFilePath(Path.Combine(folder,"vision_model.onnx"));
                imageSession=Session(imageModel,1);
            }
            var values=new float[3*224*224];
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var source=System.Drawing.Image.FromStream(stream,false,false)){
                if((long)source.Width*source.Height>40000000)throw new InvalidDataException("Image exceeds 40 megapixels.");
                try{if(source.PropertyIdList.Contains(0x112)){int orientation=source.GetPropertyItem(0x112).Value[0];var rotations=new Dictionary<int,RotateFlipType>{{2,RotateFlipType.RotateNoneFlipX},{3,RotateFlipType.Rotate180FlipNone},{4,RotateFlipType.Rotate180FlipX},{5,RotateFlipType.Rotate90FlipX},{6,RotateFlipType.Rotate90FlipNone},{7,RotateFlipType.Rotate270FlipX},{8,RotateFlipType.Rotate270FlipNone}};if(rotations.ContainsKey(orientation))source.RotateFlip(rotations[orientation]);}}catch(ArgumentException){}
                using(var resized=new Bitmap(224,224,System.Drawing.Imaging.PixelFormat.Format24bppRgb)){
                    using(var g=Graphics.FromImage(resized)){g.Clear(Color.White);g.InterpolationMode=InterpolationMode.HighQualityBicubic;float side=Math.Min(source.Width,source.Height);g.DrawImage(source,new Rectangle(0,0,224,224),(source.Width-side)/2,(source.Height-side)/2,side,side,GraphicsUnit.Pixel);}
                    var pixels=resized.LockBits(new Rectangle(0,0,224,224),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
                    try{
                        var row=new byte[224*3];
                        for(int y=0;y<224;y++){
                            Marshal.Copy(IntPtr.Add(pixels.Scan0,y*pixels.Stride),row,0,row.Length);
                            for(int x=0;x<224;x++){
                                int index=y*224+x,offset=x*3;
                                values[index]=(float)((row[offset+2]/255.0-.48145466)/.26862954);
                                values[50176+index]=(float)((row[offset+1]/255.0-.4578275)/.26130258);
                                values[100352+index]=(float)((row[offset]/255.0-.40821073)/.27577711);
                            }
                        }
                    }finally{resized.UnlockBits(pixels);}
                }
            }
            using(var input=TensorFloat.CreateFromArray(new long[]{1,3,224,224},values)){
                var binding=new LearningModelBinding(imageSession);binding.Bind("pixel_values",input);
                var result=imageSession.Evaluate(binding,"image");using(var output=(TensorFloat)result.Outputs["image_embeds"])return Normalize(output.GetAsVectorView());
            }
        }
        void ReleaseText(){
            if(textSession!=null){textSession.Dispose();textSession=null;}
            if(textModel!=null){textModel.Dispose();textModel=null;}
            tokenizer=null;
        }
        void ReleaseVision(){
            if(imageSession!=null){imageSession.Dispose();imageSession=null;}
            if(imageModel!=null){imageModel.Dispose();imageModel=null;}
        }
        public void Dispose(){ReleaseText();ReleaseVision();}
    }

    internal sealed class ClipTokenizer {
        readonly Dictionary<string,int> vocabulary=new Dictionary<string,int>();
        readonly Dictionary<string,int> merges=new Dictionary<string,int>();
        readonly Dictionary<byte,string> bytes=new Dictionary<byte,string>();
        readonly Dictionary<string,int[]> cache=new Dictionary<string,int[]>();
        static readonly Regex Pattern=new Regex(@"<\|startoftext\|>|<\|endoftext\|>|'s|'t|'re|'ve|'m|'ll|'d|[\p{L}]+|[\p{N}]|[^\s\p{L}\p{N}]+",RegexOptions.Compiled|RegexOptions.IgnoreCase);
        internal ClipTokenizer(string path){
            var json=new JavaScriptSerializer{MaxJsonLength=4*1024*1024}.Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
            var model=(Dictionary<string,object>)json["model"];
            foreach(var pair in (Dictionary<string,object>)model["vocab"])vocabulary[pair.Key]=Convert.ToInt32(pair.Value);
            int rank=0;foreach(var merge in (System.Collections.IEnumerable)model["merges"])merges[Convert.ToString(merge)]=rank++;
            var direct=Enumerable.Range(33,94).Concat(Enumerable.Range(161,12)).Concat(Enumerable.Range(174,82)).ToList();int extra=0;
            for(int i=0;i<256;i++)bytes[(byte)i]=char.ConvertFromUtf32(direct.Contains(i)?i:256+extra++);
        }
        internal long[] Encode(string text){
            text=Regex.Replace(HttpUtility.HtmlDecode(HttpUtility.HtmlDecode(text)).Normalize(NormalizationForm.FormC).Trim(),@"\s+"," ").ToLowerInvariant();
            var tokens=new List<long>{49406};
            foreach(Match match in Pattern.Matches(text)){
                string word=string.Concat(Encoding.UTF8.GetBytes(match.Value).Select(b=>bytes[b]));
                int[] encoded;
                if(!cache.TryGetValue(word,out encoded)){
                    var pieces=word.Select(c=>c.ToString()).ToList();pieces[pieces.Count-1]+="</w>";
                    while(pieces.Count>1){int best=int.MaxValue,index=-1;for(int i=0;i<pieces.Count-1;i++){int r;if(merges.TryGetValue(pieces[i]+" "+pieces[i+1],out r)&&r<best){best=r;index=i;}}if(index<0)break;string a=pieces[index],b=pieces[index+1];for(int i=0;i<pieces.Count-1;i++){if(pieces[i]==a&&pieces[i+1]==b){pieces[i]+=pieces[i+1];pieces.RemoveAt(i+1);}}}
                    encoded=pieces.Select(p=>vocabulary[p]).ToArray();if(cache.Count<2048)cache[word]=encoded;
                }
                tokens.AddRange(encoded.Select(id=>(long)id));if(tokens.Count>=76)break;
            }
            if(tokens.Count>76)tokens.RemoveRange(76,tokens.Count-76);tokens.Add(49407);
            while(tokens.Count<77)tokens.Add(49407);return tokens.ToArray();
        }
    }
}
