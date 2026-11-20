using ILGPU;
using ILGPU.Runtime;
using System.Diagnostics;
using System.Text.Json;
namespace DiscColorStudio;

// Geometry and RGB fitting share one CUDA context during ladder export.
public sealed partial class CudaLadderFit
{
 internal static string PipelineMode=>Environment.GetEnvironmentVariable("DISC_EXPORT_PIPELINE")??"fused";
 internal static bool PipelineEnabled=>PipelineMode is "geometry" or "fused";
 internal static bool FusedEnabled=>PipelineMode=="fused";
 public struct FieldInfo
 {
  public int X,Y,Width,Height,Raster;public double Step,Inner2,Outer2,Stability;
  public LVec Eye,Lamp,E0,L0,E1,L1,E2,L2,E3,L3,E4,L4,E5,L5;
  public CudaRasterOps.Warp Warp;
  public readonly LVec SampleEye(int i)=>i switch{0=>E0,1=>E1,2=>E2,3=>E3,4=>E4,_=>E5};
  public readonly LVec SampleLamp(int i)=>i switch{0=>L0,1=>L1,2=>L2,3=>L3,4=>L4,_=>L5};
 }
 public struct FieldAnswer {public LadderPixel Bands;public float U;public int Alpha;}
 private MemoryBuffer1D<int,Stride1D.Dense>? fieldInput,scaleIntegral;
 private MemoryBuffer1D<FieldAnswer,Stride1D.Dense>? fieldOutput;
 private Action<Index1D,ArrayView<int>,ArrayView<LVec>,ArrayView<double>,ArrayView<FieldAnswer>,FieldInfo>? fieldKernel;
 private Action<Index1D,ArrayView<int>,ArrayView<int>,ArrayView<int>,CudaRasterOps.Plan>? fieldScale;
 private sealed record GpuImage(MemoryBuffer1D<int,Stride1D.Dense> Pixels,int Sw,int Sh,int Width,int Height);
 private readonly Dictionary<(Layer,int,int),GpuImage> fieldImages=[];
 private WeakReference<ExportImagePool>? imageOwner;
 private void ClearImages()
 {
  foreach(var im in fieldImages.Values)
  {
   try { im.Pixels.Dispose(); }
   catch(Exception) when(Volatile.Read(ref runtimeFailure) is not null) { /* Driver already lost the context. */ }
  }
  fieldImages.Clear();imageBytes=0;Interlocked.Exchange(ref FieldCacheBytes,0);
 }
 internal static void ReleaseImages(ExportImagePool owner)
 {
  CudaLadderFit? gpu;
  lock(initGate){if(!instances.TryGetValue(true,out gpu))return;}
  lock(gpu.gate)
  {
   if(gpu.imageOwner is not null&&gpu.imageOwner.TryGetTarget(out var old)&&ReferenceEquals(old,owner))
   {
    try { gpu.ClearImages(); }
    catch(Exception error) { throw gpu.DisableDevice(error); }
    finally { gpu.imageOwner=null; }
   }
  }
 }
 private long imageBytes;
 private int directWaiting;
 private static long FieldCalls,FusedCalls,FieldPixels,FieldTransfers,FieldKernels,FieldInit,FieldScaleTicks,FieldCacheBytes,FusedFallbacks;

 internal static object PipelineStats()=>new{mode=PipelineMode,fieldCalls=FieldCalls,fusedCalls=FusedCalls,pixels=FieldPixels,transferSeconds=FieldTransfers/(double)Stopwatch.Frequency,kernelSeconds=FieldKernels/(double)Stopwatch.Frequency,initializationSeconds=FieldInit/(double)Stopwatch.Frequency,scaleSeconds=FieldScaleTicks/(double)Stopwatch.Frequency,imageBytes=FieldCacheBytes,fallbacks=FusedFallbacks};
 private void EnsurePipeline()
 {
  if(fieldKernel is not null)return;
  long t=Stopwatch.GetTimestamp();
  fieldInput=device.Allocate1D<int>(65536);fieldOutput=device.Allocate1D<FieldAnswer>(65536);
  fieldKernel=device.LoadImplicitlyGroupedStreamKernel<Index1D,ArrayView<int>,ArrayView<LVec>,ArrayView<double>,ArrayView<FieldAnswer>,FieldInfo>(FieldKernel,Math.Min(128,device.MaxNumThreadsPerGroup));
  fieldScale=device.LoadAutoGroupedStreamKernel<Index1D,ArrayView<int>,ArrayView<int>,ArrayView<int>,CudaRasterOps.Plan>(CudaRasterOps.Scale);
  var table=new int[1025];double sum=0;for(int i=0;i<table.Length;i++){double x=Math.Abs((i-512)/128d);double w=x<1?(x-2)*x*x+1:x<2?((-x+5)*x-8)*x+4:0;sum+=w*512;table[i]=(int)Math.Floor(sum+.5);}scaleIntegral=device.Allocate1D(table);
  device.Synchronize();Interlocked.Add(ref FieldInit,Stopwatch.GetTimestamp()-t);
 }
 private static FieldInfo Info(Design d,LadderField f)
 {
  var p=f.Pose;return new(){X=f.Bounds.X,Y=f.Bounds.Y,Width=f.Bounds.Width,Height=f.Bounds.Height,Step=120d/f.Grid,Inner2=d.Geometry.InnerRadiusMm*d.Geometry.InnerRadiusMm,Outer2=d.Geometry.OuterRadiusMm*d.Geometry.OuterRadiusMm,Stability=f.Layer.BandingReduction,Eye=p.Eye,Lamp=p.Lamp,E0=p.Samples[0].Eye,L0=p.Samples[0].Lamp,E1=p.Samples[1].Eye,L1=p.Samples[1].Lamp,E2=p.Samples[2].Eye,L2=p.Samples[2].Lamp,E3=p.Samples[3].Eye,L3=p.Samples[3].Lamp,E4=p.Samples[4].Eye,L4=p.Samples[4].Lamp,E5=p.Samples[5].Eye,L5=p.Samples[5].Lamp};
 }
 private static void FieldKernel(Index1D index,ArrayView<int> rgb,ArrayView<LVec> all,ArrayView<double> pars,ArrayView<FieldAnswer> output,FieldInfo info)
 {
  int k=index,row=k/info.Width,col=k%info.Width;
  double x=(info.X+col+.5)*info.Step-60,y=(info.Y+row+.5)*info.Step-60,r2=x*x+y*y;
  if(r2<info.Inner2||r2>info.Outer2){output[k]=default;return;}
  int argb=info.Raster!=0?CudaRasterOps.SamplePixel(k,rgb,info.Warp):rgb[k];int alpha=(int)((uint)argb>>24);
  if(alpha==0){output[k]=default;return;}
  var q=new Query{Rgb=argb,U=LadderPose.U(x,-y,info.Eye,info.Lamp),Stability=info.Stability,
   V0=LadderPose.U(x,-y,info.E0,info.L0),V1=LadderPose.U(x,-y,info.E1,info.L1),V2=LadderPose.U(x,-y,info.E2,info.L2),V3=LadderPose.U(x,-y,info.E3,info.L3),V4=LadderPose.U(x,-y,info.E4,info.L4),V5=LadderPose.U(x,-y,info.E5,info.L5)};
  output[k]=new(){Bands=Solve(q,all,pars),U=(float)q.U,Alpha=alpha};
 }
 private LadderField FinishField(LadderField field,FieldAnswer[] values,int[]? original,CancellationToken token,Action<int>? fitted,bool recordStatistics=true)
 {
  int active=0;Span<double> nearby=stackalloc double[6];double step=120d/field.Grid;
  for(int i=0;i<values.Length;i++)
  {
   var v=values[i];field.Alpha[i]=(byte)v.Alpha;field.U[i]=v.U;field.Bands[i]=v.Bands;if(v.Alpha==0)continue;active++;
   if(float.IsNaN(v.Bands.R))
   {
    if(original is null)throw new InvalidOperationException("Unexpected spatial degenerate fit");
    double x=(field.Bounds.X+i%field.Bounds.Width+.5)*step-60,y=(field.Bounds.Y+i/field.Bounds.Width+.5)*step-60;
    field.Pose.Nearby(x,y,nearby);field.Bands[i]=field.Model.Fit(original[i],field.Pose.At(x,y),nearby,field.Layer.BandingReduction);
   }
  }
  token.ThrowIfCancellationRequested();if(recordStatistics)Interlocked.Add(ref ValidPoints,active);fitted?.Invoke(active);return field;
 }
 internal LadderField FitField(Design d,LadderField.Prepared p,CancellationToken token,Action<int>? fitted=null,bool recordStatistics=true)
 {
  if(p.Rgb.Length==0)return p.Field;if(p.Rgb.Length>65536)throw new InvalidOperationException("Field size exceeds bounded CUDA batch");
  var rgb=new int[p.Rgb.Length];for(int i=0;i<rgb.Length;i++)rgb[i]=(p.Rgb[i]&0xffffff)|(p.Field.Alpha[i]<<24);
  FieldAnswer[] result=new FieldAnswer[rgb.Length];
  lock(gate)
  {
   token.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(disposed,this);EnsurePipeline();long t=Stopwatch.GetTimestamp();
   fieldInput!.View.BaseView.SubView(0,rgb.Length).CopyFromCPU(rgb);device.Synchronize();if(recordStatistics)Interlocked.Add(ref FieldTransfers,Stopwatch.GetTimestamp()-t);t=Stopwatch.GetTimestamp();
   fieldKernel!(rgb.Length,fieldInput.View,response.View,parameters.View,fieldOutput!.View,Info(d,p.Field));device.Synchronize();if(recordStatistics)Interlocked.Add(ref FieldKernels,Stopwatch.GetTimestamp()-t);t=Stopwatch.GetTimestamp();
   fieldOutput.View.BaseView.SubView(0,result.Length).CopyToCPU(result);device.Synchronize();if(recordStatistics)Interlocked.Add(ref FieldTransfers,Stopwatch.GetTimestamp()-t);if(recordStatistics){Interlocked.Increment(ref FieldCalls);Interlocked.Add(ref FieldPixels,rgb.Length);}
  }
  return FinishField(p.Field,result,p.Rgb,token,fitted,recordStatistics);
 }
 internal static bool TryBuild(Design d,Layer layer,Renderer renderer,ExportImagePool pool,int grid,Rectangle bounds,CancellationToken token,Action<int>? fitted,out LadderField result)
 {
  result=null!;if(!FusedEnabled||!Enabled||!d.UsesSpatialLadder||grid>=65536||layer.Kind!="image"||bounds.Width<=0||bounds.Height<=0||bounds.Width*bounds.Height>65536||Math.Abs(layer.Rotation%90)<1e-5)return false;
  if(!renderer.FullyOpaque(layer,new(grid,bounds))){Interlocked.Increment(ref FusedFallbacks);return false;}
  var gpu=Get(true);if(gpu is null)return false;
  Interlocked.Increment(ref gpu.directWaiting);
  try{return gpu.Build(d,layer,pool,grid,bounds,token,fitted,out result);}
  catch(OperationCanceledException){throw;}
  catch(Exception e){throw gpu.DisableDevice(e);}
  finally{Interlocked.Decrement(ref gpu.directWaiting);}
 }
 private bool Build(Design d,Layer layer,ExportImagePool pool,int grid,Rectangle bounds,CancellationToken token,Action<int>? fitted,out LadderField result)
 {
  result=null!;float unit=grid/120f,dw=(float)layer.Width*unit,dh=(float)layer.Height*unit;int nw=(int)Math.Ceiling(dw),nh=(int)Math.Ceiling(dh);long bytes=(long)nw*nh*4;if(bytes<=0||bytes>cacheBudget/2)return false;
  // Acquire outside the GPU lock: this may wait for a shared source/HSL job.
  using var lease=pool.Acquire(layer,false);if(nw<lease.Image.Width||nh<lease.Image.Height)return false;
  var field=LadderField.Empty(d,layer,grid,bounds);var answer=new FieldAnswer[field.Bands.Length];var info=Info(d,field);info.Raster=1;
  var key=(layer,nw,nh);
  lock(gate)
  {
   token.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(disposed,this);EnsurePipeline();
   if(imageOwner is null||!imageOwner.TryGetTarget(out var owner)||!ReferenceEquals(owner,pool))
   {ClearImages();imageOwner=new(pool);}
   if(!fieldImages.TryGetValue(key,out var entry))
   {
    while(imageBytes+bytes>cacheBudget&&fieldImages.Count>0){var old=fieldImages.First();imageBytes-=(long)old.Value.Width*old.Value.Height*4;old.Value.Pixels.Dispose();fieldImages.Remove(old.Key);}
    // Input, horizontal intermediate, and final image coexist during resampling.
    long scratch=4L*lease.Image.Height*((long)lease.Image.Width+nw);
    if(scratch+bytes>((ILGPU.Runtime.Cuda.CudaAccelerator)device).GetFreeMemory()*3/4)return false;
    long started=Stopwatch.GetTimestamp();using var toned=lease.ToneApplied?null:CudaRasterOps.ToneImage(lease.Image,(float)(layer.Contrast*layer.InputExposure),(1-(float)layer.Contrast)*.5f+(float)layer.Brightness/255f);
    var input=toned??lease.Image;using var raw=device.Allocate1D(CudaRasterOps.Read(input));var scaled=device.Allocate1D<int>(nw*nh);
    try{using var temp=device.Allocate1D<int>(nw*lease.Image.Height);var plans=CudaRasterOps.ScalePlans(lease.Image.Width,lease.Image.Height,nw,nh);fieldScale!(nw*lease.Image.Height,raw.View,temp.View,scaleIntegral!.View,plans.Horizontal);fieldScale!(nw*nh,temp.View,scaled.View,scaleIntegral.View,plans.Vertical);device.Synchronize();}
    catch{scaled.Dispose();throw;}
    entry=new(scaled,lease.Image.Width,lease.Image.Height,nw,nh);fieldImages[key]=entry;imageBytes+=bytes;Interlocked.Exchange(ref FieldCacheBytes,imageBytes);Interlocked.Add(ref FieldScaleTicks,Stopwatch.GetTimestamp()-started);
   }
   info.Warp=CudaRasterOps.Geometry(layer,new(grid,bounds),entry.Sw,entry.Sh,nw,nh,bounds.Width,bounds.Height,dw,dh);
   long t=Stopwatch.GetTimestamp();fieldKernel!(answer.Length,entry.Pixels.View,response.View,parameters.View,fieldOutput!.View,info);device.Synchronize();Interlocked.Add(ref FieldKernels,Stopwatch.GetTimestamp()-t);t=Stopwatch.GetTimestamp();
   fieldOutput.View.BaseView.SubView(0,answer.Length).CopyToCPU(answer);device.Synchronize();Interlocked.Add(ref FieldTransfers,Stopwatch.GetTimestamp()-t);Interlocked.Increment(ref FusedCalls);Interlocked.Add(ref FieldPixels,answer.Length);
  }
  result=FinishField(field,answer,null,token,fitted);return true;
 }
 private void DisposePipeline(){fieldInput?.Dispose();fieldOutput?.Dispose();scaleIntegral?.Dispose();ClearImages();}
}
