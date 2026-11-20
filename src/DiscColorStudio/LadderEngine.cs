using System.Collections.Concurrent;
using System.Text.Json;
using DvdImageSolver.Solver;
using DvdImageSolver.Encoding;
namespace DiscColorStudio;

internal sealed class LadderField
{
    internal required Layer Layer;internal required Rectangle Bounds;internal required int Grid;
    internal required LadderPose Pose;internal required LadderPixel[] Bands;internal required float[] U;
    internal required byte[] Alpha;
    internal double Azimuth;
    internal LadderMath Model=LadderMath.Shared.Value;
    internal static LadderField Build(Design design,Layer layer,Renderer renderer,int grid,Rectangle? crop=null,Action<int>? fitted=null,Action<string>? preparing=null)
    {
        var prepared=Prepare(design,layer,renderer,grid,crop,preparing);
        return Fit(design,prepared,renderer.Cancellation,Math.Min(8,Environment.ProcessorCount),fitted);
    }
    // GDI objects and renderer caches are accessed only during Prepare. Fit owns
    // plain arrays. Export gives concurrent Prepare calls independent GDI handles.
    internal sealed record Prepared(LadderField Field,int[] Rgb);
    internal static Prepared Prepare(Design design,Layer layer,Renderer renderer,int grid,Rectangle? crop=null,Action<string>? preparing=null,Design? fixedInput=null)
    {
        var bounds=Rectangle.Intersect(LayerPreview.Bounds(layer,grid),crop??new Rectangle(0,0,grid,grid));
        bool blank=bounds.Width<=0||bounds.Height<=0||renderer.EmptyImageTile(design,layer,new(grid,bounds));
        var result=Empty(design,layer,grid,bounds,blank&&fixedInput is not null);
        if(blank||result.Bands.Length==0)return new(result,[]);
        var input=fixedInput??DrawingInput(design);
        preparing?.Invoke(layer.Name);
        bool opaque=renderer.FullyOpaque(layer,new(grid,bounds));
        if(opaque)Array.Fill(result.Alpha,(byte)255);
        else{using var coverage=renderer.Composite(input,new(grid,bounds),[layer],true,coverageOnly:true);result.Alpha=Renderer.ReadAlpha(coverage);}
        if (!result.Alpha.Any(a=>a!=0)) return new(result,[]);
        int index=design.Layers.FindIndex(l=>l.Id==layer.Id);
        using var source=renderer.Composite(input,new(grid,bounds),opaque?[layer]:input.Layers.Take(index+1).ToArray());
        return new(result,AngleColorEngine.Pixels(source));
    }
    internal static Design DrawingInput(Design design)
    {
        var input=design.Clone();
        input.Palette.Single(s=>s.Id==input.BackgroundId).CameraRgb=[0,0,0];
        return input;
    }
    internal static LadderField Empty(Design design,Layer layer,int grid,Rectangle bounds,bool blank=false)
    {
        var pose=LadderPose.ForLayer(layer);int count=blank?0:Math.Max(0,bounds.Width)*Math.Max(0,bounds.Height);
        return new LadderField{Model=LadderMath.For(design),Azimuth=Math.Atan2(layer.Y,layer.X),Layer=layer,Bounds=bounds,Grid=grid,Pose=pose,Bands=new LadderPixel[count],U=new float[count],Alpha=new byte[count]};
    }
    internal static LadderField Fit(Design design,Prepared prepared,CancellationToken token,int parallelism,Action<int>? fitted=null,Action<int,Action<int>>? schedule=null)
    {
        token.ThrowIfCancellationRequested();
        var result=prepared.Field;var rgb=prepared.Rgb;
        if(rgb.Length==0)return result;
        var bounds=result.Bounds;var layer=result.Layer;var pose=result.Pose;
        var model=result.Model;double step=120d/result.Grid;
        void Row(int row)
        {
            token.ThrowIfCancellationRequested();
            Span<double> nearby=stackalloc double[6];double y=(bounds.Y+row+.5)*step-60;int completed=0;
            for(int col=0;col<bounds.Width;col++)
            {
                int k=row*bounds.Width+col;double x=(bounds.X+col+.5)*step-60,r2=x*x+y*y;
                if(result.Alpha[k]==0||r2<design.Geometry.InnerRadiusMm*design.Geometry.InnerRadiusMm||r2>design.Geometry.OuterRadiusMm*design.Geometry.OuterRadiusMm){result.Alpha[k]=0;continue;}
                double u=pose.At(x,y);pose.Nearby(x,y,nearby);result.U[k]=(float)u;
                result.Bands[k]=model.Fit(rgb[k],u,nearby,layer.BandingReduction);completed++;
            }
            if(completed>0)fitted?.Invoke(completed);
        }
        // Export shares row chunks across its existing block workers. The preview
        // can use Parallel.For independently; export creates no nested worker pool.
        if(schedule is not null)schedule(bounds.Height,Row);
        else if(parallelism==1){for(int row=0;row<bounds.Height;row++)Row(row);}
        else Parallel.For(0,bounds.Height,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=parallelism},Row);
        return result;
    }
    internal bool Index(double x,double y,out int k)
    {
        int ix=(int)Math.Floor((x+60)*Grid/120),iy=(int)Math.Floor((y+60)*Grid/120);
        if(!Bounds.Contains(ix,iy)){k=0;return false;}k=(iy-Bounds.Top)*Bounds.Width+ix-Bounds.Left;return Alpha[k]>0;
    }
    internal Bitmap Display(CancellationToken token,LadderView? view=null)
    {
        var output=new int[Bands.Length];var model=Model;var observer=(view??new LadderView()).Pose(Layer);double step=120d/Grid;
        Parallel.For(0,Bounds.Height,new ParallelOptions{CancellationToken=token},row=>
        {for(int col=0;col<Bounds.Width;col++){int k=row*Bounds.Width+col;if(Alpha[k]!=0)output[k]=(model.Display(model.Predict(Bands[k],U[k],observer.At((Bounds.X+col+.5)*step-60,(Bounds.Y+row+.5)*step-60)))&0xffffff)|(255<<24);}});
        return AngleColorEngine.BitmapFrom(output,Bounds.Width,Bounds.Height);
    }
}
public sealed record LadderView(bool Unified=false,double Rotation=0,double TiltX=0,double TiltY=0,LadderReference? Reference=null,double HeadShift=0)
{
    internal LadderPose Pose(Layer l)=>LadderPose.ForLayer(Unified?Reference?.Layer()??new Layer{X=1,Y=0}:l,Rotation,TiltX,TiltY,HeadShift);
}
internal static class LadderEngine
{
    internal static Bitmap Render(Design design,Renderer renderer,int size,Rectangle region,LadderView? view=null)
    {
        var result=new Bitmap(region.Width,region.Height);try { using var graphics=Graphics.FromImage(result);graphics.Clear(Color.FromArgb(35,32,40));
        foreach(var layer in design.Layers.Where(l=>l.Visible&&l.Opacity>0))
        {
            int grid=Math.Min(size,design.ImageRasterSize(layer));double scale=grid/(double)size;
            var crop=Rectangle.FromLTRB((int)Math.Floor(region.Left*scale),(int)Math.Floor(region.Top*scale),(int)Math.Ceiling(region.Right*scale),(int)Math.Ceiling(region.Bottom*scale));
            var bounds=Rectangle.Intersect(LayerPreview.Bounds(layer,grid),crop);if(bounds.IsEmpty||bounds.Width<=0||bounds.Height<=0)continue;
            int index=design.Layers.IndexOf(layer);
            string key="ladder2:"+JsonSerializer.Serialize(new{layers=design.Layers.Take(index+1),grid,bounds,design.Geometry,design.ColourMethod,design.LadderModelVersion,renderer.InteractivePreview},Design.Json);
            var field=renderer.LadderField(key,()=>LadderField.Build(design,layer,renderer,grid,bounds));
            using var patch=field.Display(renderer.Cancellation,view);
            graphics.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Half;
            graphics.DrawImage(patch,new RectangleF((float)(bounds.X/scale-region.X),(float)(bounds.Y/scale-region.Y),(float)(bounds.Width/scale),(float)(bounds.Height/scale)),new Rectangle(0,0,patch.Width,patch.Height),GraphicsUnit.Pixel);
        }
        return result; } catch { result.Dispose(); throw; }
    }
    internal static string Guidance(Design d,Layer? layer)
    {
        if(layer is null)return Ui.Text("选择图片查看观看位置与色域覆盖。");
        var pose=LadderPose.ForLayer(layer);double angle=layer.Rotation*Math.PI/180,c=Math.Cos(angle),s=Math.Sin(angle);int valid=0,good=0;double lo=2,hi=0;
        for(int j=0;j<19;j++)for(int i=0;i<25;i++)
        {double a=((i+.5)/25-.5)*layer.Width,b=((j+.5)/19-.5)*layer.Height,x=layer.X+c*a-s*b,y=layer.Y+s*a+c*b,r=Math.Sqrt(x*x+y*y);if(r<d.Geometry.InnerRadiusMm||r>d.Geometry.OuterRadiusMm)continue;
         double u=pose.At(x,y);lo=Math.Min(lo,u);hi=Math.Max(hi,u);valid++;if(u>=.24270773575746876&&u<=.4126031507876969)good++;}
        double turn=Math.Atan2(layer.Y,layer.X)*180/Math.PI;
        string message=layer.X*layer.X+layer.Y*layer.Y<1e-12?Ui.Text("图片跨盘心：使用 3 点钟方向作为观看参考。"):Ui.Format("观看：将图片中心转到 3 点钟方向（转盘 {0:+0.0;-0.0;0}°）。",-turn);
        if(layer.LadderObservation is {} observation)
            message=Ui.Format("箭头指向观看者：方位 {0:0.0}°，倾角 {1:0.0}°，距离 {2:0} mm。",observation.WorldAzimuth(layer),observation.ResolvedInclination(layer),observation.Distance);
        if(valid==0)return message+"\n"+Ui.Text("当前图片位于可记录环带之外。");
        return message+"\n"+Ui.Format("主要波段覆盖：{0:P0}；导出采样：{1:0.###} μm/格。",good/(double)valid,120000d/d.ImageRasterSize(layer))+(good<valid?"\n"+Ui.Text(layer.LadderObservation is null?"部分区域颜色较弱；缩小图片或沿半径展开可改善覆盖。":"部分区域波段覆盖较弱，可调整箭头、倾角或图片位置并检查模拟颜色。"):"");
    }
}
internal sealed class LadderEncoder:IDisposable
{
    private sealed record Source(Layer Layer,int Grid,Rectangle Bounds);
    private sealed class Worker(int count){internal LadderField?[] Last=new LadderField?[count];
        internal long Turn=long.MinValue;
        internal LadderMath.TurnRecipe Recipe;
        internal LadderMath.CarrierCache Carrier;
        internal LadderField? LastField;
        internal int Cell;
        internal byte Code;}
    private readonly Design design;
    private readonly Design drawingInput;
    private readonly Dictionary<(int Layer,int X,int Y),TileEntry> transparentTiles=[];
    private readonly LadderExportProgress activity;
    private readonly Source[] sources;
    private readonly LadderMath model;
    private readonly Renderer renderer;
    private readonly Renderer[] renderers;
    private readonly ConcurrentQueue<Renderer> availableRenderers=new();
    private readonly ExportImagePool? exportImages;
    private readonly Dictionary<Renderer,ExportRasterWorker.Client> rasterWorkers=[];
    private readonly object cacheGate=new();
    private readonly SemaphoreSlim renderGate;
    private readonly LadderParallelPlan plan;
    private readonly LadderWorkQueue work;
    private sealed class TileEntry{internal int Started,Completed;internal LadderField? Field;internal LinkedListNode<(int Layer,int X,int Y)>? Node;}
    private readonly Dictionary<(int Layer,int X,int Y),TileEntry> tiles=[];
    private readonly LinkedList<(int Layer,int X,int Y)> order=[];
    private readonly ThreadLocal<Worker> workers;
    private const int TileSize=128;
    internal LadderEncoder(Design document,IProgress<EncodingProgress>? progress,CancellationToken token,LadderParallelPlan? parallelPlan=null)
    {
        activity=new(progress,document.UsesSpatialLadder);design=document.Clone();SpatialLadder.Prepare(design);model=LadderMath.For(design);plan=parallelPlan??LadderParallelPlan.Current();
        drawingInput=LadderField.DrawingInput(design);
        work=new(token,plan.Workers);
        bool rotated=design.Layers.Any(l=>l.Visible&&l.Kind=="image"&&l.Rotation%360!=0);
        int isolated=0; // Local source cropping removes full-image GDI work; share source pixels in this process.
        int rendering=rotated?Math.Min(8,plan.Workers):1;
        if(rotated)exportImages=new(design,work);
        renderGate=new(rendering,rendering);renderers=new Renderer[rendering];
        for(int i=0;i<renderers.Length;i++)
        {
            var r=exportImages is null?new Renderer():new Renderer(exportImages);
            r.Cancellation=work.Token;r.ColorParallelism=1;r.ColorSchedule=work.ForColors;r.ConfigureExportColorCache();
            renderers[i]=r;availableRenderers.Enqueue(r);
            if(isolated>0)rasterWorkers.Add(r,new(design,work.Token));
        }
        renderer=renderers[0];
        sources=design.Layers.Where(l=>l.Visible&&l.Opacity>0).Select(l=>new Source(l,design.ImageRasterSize(l),LayerPreview.Bounds(l,design.ImageRasterSize(l)))).ToArray();
        workers=new(()=>new Worker(sources.Length),true);
        activity.Start();
    }
    // Diagnostic reference is intentionally separate from the bounded production cache.
    internal IReadOnlyList<LadderField> Fields=>sources.Select(s=>LadderField.Build(design,s.Layer,renderer,s.Grid)).ToArray();
    internal int[] Grids=>sources.Select(s=>s.Grid).ToArray();
    private TileEntry Entry((int Layer,int X,int Y) key,TileEntry? queued=null)
    {
        lock(cacheGate)
        {
            if(transparentTiles.TryGetValue(key,out var blank))return blank;
            if(tiles.TryGetValue(key,out var entry))
            {if(queued is null){order.Remove(entry.Node!);order.AddLast(entry.Node!);}return entry;}
            entry=queued??new();tiles[key]=entry;entry.Node=queued is null?order.AddLast(key):order.AddFirst(key);
            // Adjacent spiral turns revisit active tiles for hundreds of tracks.
            // Keep recently demanded tiles instead of evicting by creation time.
            var node=order.First;
            while(tiles.Count>plan.CachedTiles&&node is not null)
            {var next=node.Next;var old=tiles[node.Value];if(Volatile.Read(ref old.Completed)!=0){
                if(old.Field is { Alpha.Length:0 }&&transparentTiles.Count<plan.CachedTiles*16)
                    transparentTiles[node.Value]=old;
                tiles.Remove(node.Value);order.Remove(node);old.Node=null;
            }node=next;}
            return entry;
        }
    }
    private void BuildTile((int Layer,int X,int Y) key,TileEntry entry)
    {
        if(Interlocked.CompareExchange(ref entry.Started,1,0)!=0)return;
        try
        {
            var src=sources[key.Layer];var bounds=Rectangle.Intersect(src.Bounds,new Rectangle(key.X*TileSize,key.Y*TileSize,TileSize,TileSize));
            LadderField.Prepared prepared;
            while(!renderGate.Wait(0)){work.Assist(()=>renderGate.CurrentCount>0);work.Check();}
            if(!availableRenderers.TryDequeue(out var raster)){renderGate.Release();throw new InvalidOperationException("Missing export renderer");}
            try{work.Check();activity.Preparing(src.Layer.Name);if(exportImages is not null && CudaLadderFit.TryBuild(design,src.Layer,raster,exportImages,src.Grid,bounds,work.Token,n=>activity.Fitted(src.Layer.Name,n),out var fused)){entry.Field=fused;return;}prepared=rasterWorkers.TryGetValue(raster,out var isolated)?isolated.Prepare(src.Layer,src.Grid,bounds):LadderField.Prepare(design,src.Layer,raster,src.Grid,bounds,activity.Preparing,drawingInput);}
            finally{availableRenderers.Enqueue(raster);renderGate.Release();work.Wake();}
            if(prepared.Rgb.Length==0)
            {
                var empty=prepared.Field;empty.Alpha=[];empty.U=[];empty.Bands=[];entry.Field=empty;return;
            }
            if(!CudaLadderFit.TryFit(design,prepared,work.Token,n=>activity.Fitted(src.Layer.Name,n),work.ForRows,out var fittedField,plan.Workers))
                fittedField=LadderField.Fit(design,prepared,work.Token,1,n=>activity.Fitted(src.Layer.Name,n),work.ForRows);
            entry.Field=fittedField;
        }
        catch(Exception ex){work.Fail(ex);throw;}
        finally{Volatile.Write(ref entry.Completed,1);work.Wake();}
    }
    private LadderField Tile(int layer,int ix,int iy)
    {
        var key=(layer,ix/TileSize,iy/TileSize);var entry=Entry(key);
        BuildTile(key,entry);work.Until(()=>Volatile.Read(ref entry.Completed)!=0,allowAhead:true);
        work.Check();return entry.Field!;
    }
    private void LookAhead(int layer,double x,double y)
    {
        if(renderers.Length<2||sources[layer].Layer.Rotation%360==0)return;
        var src=sources[layer];double radius=Math.Sqrt(x*x+y*y);if(radius<1)return;
        double angle=Math.Atan2(y,x),step=TileSize*120d/src.Grid/radius;
        // Predict nearby angular tiles, not their colours. Their 128-cell raster,
        // recipe fit and DVD encoding remain identical to demand computation.
        for(int i=1;i<=Math.Min(4,renderers.Length*2);i++)foreach(int direction in new[]{1,-1})
        {
            double a=angle+direction*i*step;
            int ix=(int)Math.Floor((radius*Math.Cos(a)+60)*src.Grid/120),iy=(int)Math.Floor((radius*Math.Sin(a)+60)*src.Grid/120);
            if(!src.Bounds.Contains(ix,iy))continue;
            var key=(layer,ix/TileSize,iy/TileSize);TileEntry entry;
            lock(cacheGate)
            {
                if(tiles.ContainsKey(key)||transparentTiles.ContainsKey(key))continue;
                // Registration occurs only once; a demand can claim this job first.
                entry=new();
                if(!work.Ahead(()=>BuildTile(key,entry)))return;
                Entry(key,entry);
            }
        }
    }
    internal bool At(double x,double y,out LadderField? field,out int k)
    {
        var worker=workers.Value!;
        for(int n=sources.Length-1;n>=0;n--)
        {
            var src=sources[n];int ix=(int)Math.Floor((x+60)*src.Grid/120),iy=(int)Math.Floor((y+60)*src.Grid/120);
            if(!src.Bounds.Contains(ix,iy))continue;
            var f=worker.Last[n];if(f is null||!f.Bounds.Contains(ix,iy)){LookAhead(n,x,y);worker.Last[n]=f=Tile(n,ix,iy);}
            k=(iy-f.Bounds.Top)*f.Bounds.Width+ix-f.Bounds.Left;
            if(f.Alpha.Length!=0&&f.Alpha[k]!=0){field=f;return true;}
        }
        field=null;k=0;return false;
    }
    internal static byte Code(LadderMath model,LadderPixel bands,double u,double azimuth,double trackAngle)
    {
        if(model.IsSpatial)return model.SpatialCode(bands,u,trackAngle);
        long turn=(long)Math.Floor((trackAngle-azimuth)/(2*Math.PI)+.5);
        int slot=(int)((turn%model.Cycle.Length+model.Cycle.Length)%model.Cycle.Length),v=model.Cycle[slot];
        long cycle=(long)Math.Floor(turn/(double)model.Cycle.Length),rank=cycle*model.Data.Carriers[v].Count+model.Rank[slot];
        double level=model.Weights(v,u).Dot(bands.Vector)*model.Data.Carriers[v].Gain;
        double threshold=.5+v*.7548776662466927+rank*.5698402909980532;threshold-=Math.Floor(threshold);
        return level>threshold?(byte)v:(byte)0x66;
    }
    internal byte Sample(DvdCodewordSample point)
    {
        if(!At(point.Xmm,point.Ymm,out var f,out int k))return 0xA5;
        if(!model.IsSpatial)return Code(model,f!.Bands[k],f.U[k],f.Azimuth,point.TrackAngleRadians);
        var worker=workers.Value!;
        long turn=(long)Math.Floor(point.TrackAngleRadians/(2*Math.PI)+.5);
        if(turn!=worker.Turn){worker.Recipe=model.PrepareTurn(turn);worker.Turn=turn;worker.Carrier=default;}
        else if(worker.LastField==f&&worker.Cell==k)return worker.Code;
        worker.LastField=f;worker.Cell=k;
        return worker.Code=model.SpatialCode(f!.Bands[k],f.U[k],worker.Recipe,ref worker.Carrier);
    }
    internal void FinishBlock(uint lba,byte[] payload)
    {
        Span<byte> code=stackalloc byte[2048];
        for(int sector=0;sector<16;sector++)
        {
            var span=payload.AsSpan(sector*2048,2048);span.CopyTo(code);
            ResolveSector(code,span);
        }
    }
    private static bool FrameStart(int p)=>((12+p)%172) is 0 or 91;
    internal void ResolveSector(ReadOnlySpan<byte> code,Span<byte> output)
    {
        int previousStart=0;byte previous=0xA5;
        for(int start=0;start<2048;)
        {
            byte c=code[start];int end=start+1;while(end<2048&&!FrameStart(end)&&code[end]==c)end++;
            bool str=c<model.Data.Carriers.Length,prevFill=start>0&&previous==0xA5,fs=FrameStart(start),ss=start==0,touching=str||(start>0&&previous<model.Data.Carriers.Length);
            int behind=FrameStart(previousStart)?0:Math.Clamp(2-(start-previousStart),0,2),need=fs?0:ss?2:prevFill?behind:touching?2:0;
            if(!(str||(c!=0xA5&&touching&&!prevFill&&!fs&&!ss)))need=0;
            if(c==0x66&&ss)need=2;
            if(c==0x66&&prevFill)need=behind;
            int length=end-start-need,trim=str&&length>0&&end<2048&&!FrameStart(end)?model.Data.Carriers[c].Trim[Math.Clamp(length,0,91)]:0;
            for(int i=start;i<end;i++)output[i]=str?(i-start>=need&&i-start<need+length-trim?model.Data.Carriers[c].Bytes[i-start-need]:(byte)0xA5):(i-start<need?(byte)0xA5:c);
            previousStart=start;previous=c;start=end;
        }
    }
    internal static void Write(Design design,Stream output,uint start,uint count,IProgress<EncodingProgress>? progress,CancellationToken token)
    {
        WriteWithPlan(design,output,start,count,progress,token,LadderParallelPlan.Current());
    }
    internal static void WriteWithPlan(Design design,Stream output,uint start,uint count,IProgress<EncodingProgress>? progress,CancellationToken token,LadderParallelPlan plan)
    {
        token.ThrowIfCancellationRequested();
        var gpu=CudaLadderFit.Get(design.UsesSpatialLadder);
        token.ThrowIfCancellationRequested();
        using var sampler=new LadderEncoder(design,progress,token,plan);var g=design.Geometry;
        var mapping=new ImageMappingOptions(checked((uint)g.Sectors),g.InnerRadiusMm,g.OuterRadiusMm,133.3,0,true,128,1,PitchLinear:g.PitchLinear,PitchQuadratic:g.PitchQuadratic,PitchCubic:g.PitchCubic);
        var options=new MultiBlockSolveOptions(start,count,0x30000,1,4,1,64,.25,false,mapping,Algorithm:SolverAlgorithm.Dispersion,FastParallelism:plan.Workers);
        try{FastDispersionImageWriter.WriteScrambledCodewordPatternStream(sampler.Sample,output,options,sampler.activity.Written,token,sampler.FinishBlock);}
        catch{token.ThrowIfCancellationRequested();gpu?.CheckDevice();sampler.work.Check();throw;}
        gpu?.CheckDevice();
    }
    public void Dispose(){foreach(var client in rasterWorkers.Values)client.Dispose();foreach(var r in renderers)r.Dispose();exportImages?.Dispose();workers.Dispose();renderGate.Dispose();work.Dispose();tiles.Clear();transparentTiles.Clear();}
}

// Reports work inside a DVD batch as well as committed output. Progress always
// denotes written sectors; recipe counters remain explicit work counters.
internal sealed class LadderExportProgress(IProgress<EncodingProgress>? progress,bool spatial)
{
    private readonly object gate=new();
    private readonly System.Diagnostics.Stopwatch clock=System.Diagnostics.Stopwatch.StartNew();
    private long fitted,lastReport;
    private double fraction=.02;
    internal void Start()=>progress?.Report(new(Ui.Text("按每张图片的采样精度计算周期梯配方…")+" · "+CudaLadderFit.BackendLabel(spatial),fraction));
    internal void Preparing(string name)
    {
        if(progress is null)return;
        lock(gate)
        {
            long now=clock.ElapsedMilliseconds;
            if(lastReport!=0 && now-lastReport<1000)return;
            lastReport=now;
            progress.Report(new(Ui.Format("准备图片颜色：{0} · {1:0} 秒",name,clock.Elapsed.TotalSeconds),fraction));
        }
    }
    internal void Fitted(string name,int count)
    {
        if(progress is null)return;
        long total=Interlocked.Add(ref fitted,count);
        lock(gate)
        {
            long now=clock.ElapsedMilliseconds;
            if(total!=count && now-lastReport<250)return;
            lastReport=now;
            progress.Report(new(Ui.Format("计算周期梯配方：{0} · 已计算 {1:N0} 个采样点 · {2:0} 秒",name,Interlocked.Read(ref fitted),clock.Elapsed.TotalSeconds)+" · "+CudaLadderFit.BackendLabel(spatial),fraction));
        }
    }
    internal void Written(FastDvdStreamProgress value)
    {
        if(progress is null)return;
        lock(gate)
        {
            fraction=.02+.95*value.Fraction;
            long now=clock.ElapsedMilliseconds;
            if(now-lastReport<250 && value.CompletedBlocks!=value.TotalBlocks)return;
            lastReport=now;
            progress.Report(new(Ui.Format("生成 DVD 镜像 {0:P1}",value.Fraction),fraction));
        }
    }
}
