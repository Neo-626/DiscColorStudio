using ILGPU;
using ILGPU.Algorithms;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using System.Diagnostics;
namespace DiscColorStudio;

// Frozen-export CUDA backend. Same FP64 physical model and solver; CPU fallback is explicit in diagnostics.
public sealed partial class CudaLadderFit:IDisposable
{
    internal static bool Enabled=>Environment.GetEnvironmentVariable("DISC_EXPORT_CUDA")!="0";
    private static readonly object initGate=new();
    private static readonly Dictionary<bool,CudaLadderFit> instances=[];
    private static readonly HashSet<bool> unavailable=[];
    internal static string? Failure;
    internal static CudaLadderFit? Get(bool spatial)
    {
        if(!Enabled)return null;
        lock(initGate)
        {
            if(unavailable.Contains(spatial))return null;
            if(instances.TryGetValue(spatial,out var existing))return existing;
            try{return instances[spatial]=OpenCompatibleDevice(spatial);}
            catch(Exception e){Failure=e.Message;unavailable.Add(spatial);return null;}
        }
    }
    internal static bool TryFit(Design design,LadderField.Prepared prepared,CancellationToken token,Action<int>? fitted,Action<int,Action<int>>? schedule,out LadderField result,int workers)
    {
        result=prepared.Field;token.ThrowIfCancellationRequested();if(prepared.Rgb.Length==0)return true;var gpu=Get(result.Model.IsSpatial);if(gpu is null)return false;
        bool exclusive=Environment.GetEnvironmentVariable("DISC_EXPORT_CUDA")=="only";
        if(!exclusive)
        {
            int pending=Interlocked.Increment(ref gpu.busy);
            int allowed=PipelineEnabled?QueueLimit(gpu.cpuProbeMs,gpu.gpuProbeMs,workers):1;
            Volatile.Write(ref gpu.lastQueueLimit,allowed);
            if(pending>allowed||Volatile.Read(ref gpu.directWaiting)>allowed)
            {Interlocked.Decrement(ref gpu.busy);return false;}
        }
        try{result=PipelineEnabled?gpu.FitField(design,prepared,token,fitted):gpu.Fit(design,prepared,token,1,fitted,schedule);return true;}
        catch(OperationCanceledException){throw;}
        catch(Exception e){throw gpu.DisableDevice(e);}
        finally{if(!exclusive)Interlocked.Decrement(ref gpu.busy);}
    }
    private readonly object gate=new();
    private int busy;
    private readonly LadderMath model;
    internal static string BackendLabel(bool spatial)
    {
        lock(initGate)
        {
            if(!Enabled)return "CPU";
            if(unavailable.Contains(spatial))return Ui.Text("CPU · CUDA 不可用");
            return instances.TryGetValue(spatial,out var gpu) ? "CPU + CUDA · "+gpu.device.Name : "CPU";
        }
    }
    internal void CheckDevice()
    {
        if(Volatile.Read(ref runtimeFailure) is { } failure)throw new CudaExportException(failure);
    }
    private readonly Context context;
    private readonly Accelerator device;
    private readonly MemoryBuffer1D<LVec,Stride1D.Dense> response;
    private readonly MemoryBuffer1D<double,Stride1D.Dense> parameters;
    private readonly MemoryBuffer1D<Query,Stride1D.Dense> queries;
    private readonly MemoryBuffer1D<LadderPixel,Stride1D.Dense> answers;
    private readonly Action<Index1D,ArrayView<Query>,ArrayView<LVec>,ArrayView<double>,ArrayView<LadderPixel>> kernel;
    public struct Query
    {
        public int Rgb;public double U,Stability,V0,V1,V2,V3,V4,V5;
        public readonly double View(int i)=>i switch{0=>V0,1=>V1,2=>V2,3=>V3,4=>V4,_=>V5};
    }
    internal static long TransferTicks,KernelTicks,InitTicks,Calls,Points,ValidPoints;
    internal static object Stats(){lock(initGate){var gpu=instances.GetValueOrDefault(true)??instances.GetValueOrDefault(false);return new{enabled=Enabled,device=gpu?.device.Name,adapter=gpu==null?null:new{gpu.cpuProbeMs,gpu.gpuProbeMs,gpu.cacheBudget,queueLimit=gpu.lastQueueLimit},failure=Failure,initializationSeconds=InitTicks/(double)Stopwatch.Frequency,transferSeconds=TransferTicks/(double)Stopwatch.Frequency,kernelSeconds=KernelTicks/(double)Stopwatch.Frequency,calls=Calls,points=Points,validPoints=ValidPoints,pipeline=PipelineStats()};}}
    private CudaLadderFit(Context ctx,CudaDevice selected,bool spatial)
    {
        var started=Stopwatch.GetTimestamp();
        try {
        context=ctx;
        device=selected.CreateAccelerator(context);
        kernel=device.LoadAutoGroupedStreamKernel<Index1D,ArrayView<Query>,ArrayView<LVec>,ArrayView<double>,ArrayView<LadderPixel>>(Kernel);
        var m=spatial?LadderMath.Spatial.Value:LadderMath.Shared.Value;model=m;var d=m.Data;int n=d.OffResponse.Length;
        var values=d.OffResponse.Select(LadderMath.V).Concat(d.Carriers.SelectMany(c=>c.Values)).ToArray();
        if(values.Length!=(d.Carriers.Length+1)*n)throw new InvalidDataException("Response grids differ");
        var constants=new double[602];constants[0]=n;constants[1]=d.UStep;constants[2]=d.Exposure;constants[3]=.5*Math.Log(m.Slots[0].Period/m.Slots[1].Period);
        constants[4]=m.White.X;constants[5]=m.White.Y;constants[6]=m.White.Z;constants[7]=m.Cycle.Length;
        for(int k=0;k<d.Carriers.Length;k++)constants[400+k]=d.Carriers[k].Period;
        for(int k=0;k<30;k++){constants[500+k]=m.Slots[k].Count/(double)m.Cycle.Length*m.Slots[k].Gain;constants[540+k]=m.Slots[k].Period;}
        constants[600]=d.Carriers.Length;constants[601]=spatial?1:0;
        for(int k=0;k<256;k++)constants[68+k]=LadderMath.Linear(k/255d);
        constants[324]=Math.Log(580);constants[325]=Math.Log(490);constants[326]=Math.Pow(6d/29,3);constants[327]=1/(3*Math.Pow(6d/29,2));
        response=device.Allocate1D(values);parameters=device.Allocate1D(constants);
        queries=device.Allocate1D<Query>(65536);answers=device.Allocate1D<LadderPixel>(65536);
        device.Synchronize();ProbeHardware(spatial);Interlocked.Add(ref InitTicks,Stopwatch.GetTimestamp()-started);
        AppDomain.CurrentDomain.ProcessExit+=(_,_)=>Dispose();
        } catch
        {
            try { DisposePipeline();answers?.Dispose();queries?.Dispose();parameters?.Dispose();response?.Dispose(); }
            catch { /* The candidate may have lost its driver context. */ }
            try { device?.Dispose(); } catch { }
            throw;
        }
    }
    internal LadderPixel[] Batch(Query[] input)
    {
        var gpu=this;var output=new LadderPixel[input.Length];
        lock(gpu.gate)
        {
            ObjectDisposedException.ThrowIf(gpu.disposed,gpu);
            for(int offset=0;offset<input.Length;offset+=65536)
            {
                int n=Math.Min(65536,input.Length-offset);long t=Stopwatch.GetTimestamp();
                gpu.queries.View.BaseView.SubView(0,n).CopyFromCPU(input.AsSpan(offset,n));gpu.device.Synchronize();
                Interlocked.Add(ref TransferTicks,Stopwatch.GetTimestamp()-t);t=Stopwatch.GetTimestamp();
                gpu.kernel(n,gpu.queries.View,gpu.response.View,gpu.parameters.View,gpu.answers.View);gpu.device.Synchronize();
                Interlocked.Add(ref KernelTicks,Stopwatch.GetTimestamp()-t);t=Stopwatch.GetTimestamp();
                gpu.answers.View.BaseView.SubView(0,n).CopyToCPU(output.AsSpan(offset,n));gpu.device.Synchronize();
                Interlocked.Add(ref TransferTicks,Stopwatch.GetTimestamp()-t);Interlocked.Increment(ref Calls);Interlocked.Add(ref Points,n);
            }
        }
        for(int i=0;i<output.Length;i++)if(float.IsNaN(output[i].R))
        {var q=input[i];output[i]=model.Fit(q.Rgb,q.U,new[]{q.V0,q.V1,q.V2,q.V3,q.V4,q.V5},q.Stability);}
        return output;
    }
    internal LadderField Fit(Design design,LadderField.Prepared prepared,CancellationToken token,int parallelism,Action<int>? fitted,Action<int,Action<int>>? schedule)
    {
        var result=prepared.Field;var bounds=result.Bounds;var pose=result.Pose;var layer=result.Layer;double step=120d/result.Grid;
        var input=new Query[prepared.Rgb.Length];
        void Row(int row)
        {
            token.ThrowIfCancellationRequested();Span<double> v=stackalloc double[6];
            double y=(bounds.Y+row+.5)*step-60;
            for(int col=0;col<bounds.Width;col++)
            {
                int k=row*bounds.Width+col;double x=(bounds.X+col+.5)*step-60,r2=x*x+y*y;
                if(result.Alpha[k]==0||r2<design.Geometry.InnerRadiusMm*design.Geometry.InnerRadiusMm||r2>design.Geometry.OuterRadiusMm*design.Geometry.OuterRadiusMm){result.Alpha[k]=0;continue;}
                double u=pose.At(x,y);pose.Nearby(x,y,v);result.U[k]=(float)u;
                input[k]=new Query{Rgb=prepared.Rgb[k],U=u,Stability=layer.BandingReduction,V0=v[0],V1=v[1],V2=v[2],V3=v[3],V4=v[4],V5=v[5]};
            }

        }
        if(schedule is not null)schedule(bounds.Height,Row);
        else Parallel.For(0,bounds.Height,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=parallelism},Row);
        token.ThrowIfCancellationRequested();result.Bands=Batch(input);token.ThrowIfCancellationRequested();int count=result.Alpha.Count(a=>a!=0);Interlocked.Add(ref ValidPoints,count);fitted?.Invoke(count);return result;
    }
    private static void Kernel(Index1D i,ArrayView<Query> queries,ArrayView<LVec> all,ArrayView<double> pars,ArrayView<LadderPixel> output)=>output[i]=Solve(queries[i],all,pars);
    private static double Clamp(double x,double lo,double hi)=>Math.Min(hi,Math.Max(lo,x));
    private static double Derivative(double x,ArrayView<double> pars)=>x>pars[326]?1/(3*Math.Pow(Math.Max(x,1e-12),2d/3)):pars[327];
    private static LVec Weights(int k,double u,ArrayView<double> pars)
    {double wavelength=Math.Max(u,1e-9)*pars[400+k]*133.3;
     // Wide guard bands keep every interpolation transition on the original logarithmic path.
     if(pars[3]<.03){
         if(wavelength<470)return new(0,0,1);
         if(wavelength>600)return new(1,0,0);
         if(wavelength>510&&wavelength<560)return new(0,1,0);
     }
     double lam=Math.Log(wavelength),half=pars[3];double red=Clamp((lam+half-pars[324])/(2*half),0,1),blue=Clamp((pars[325]-lam+half)/(2*half),0,1);return new(red,1-red-blue,blue);}
    private static void Affine(ArrayView<LVec> weights,int first,int count,double view,ArrayView<LVec> a,out LVec b,ArrayView<LVec> all,ArrayView<double> pars)
    {
        int n=(int)pars[0];double f=Clamp(Math.Abs(view)/pars[1],0,n-1);int lower=(int)f,upper=Math.Min(lower+1,n-1);double fraction=f-lower;
        b=all[lower]+(all[upper]-all[lower])*fraction;for(int k=0;k<3;k++)a[k]=default;
        for(int offset=0;offset<count;offset++)
        {
            int k=first+offset;var w=weights[offset];if(w.X==0&&w.Y==0&&w.Z==0)continue;
            int start=(k+1)*n;var value=all[start+lower]+(all[start+upper]-all[start+lower])*fraction;
            var difference=(value-b)*(pars[601]!=0?1:pars[500+k]);
            if(w.X!=0)a[0]+=difference*w.X;if(w.Y!=0)a[1]+=difference*w.Y;if(w.Z!=0)a[2]+=difference*w.Z;
        }
        b/=pars[2];for(int k=0;k<3;k++)a[k]/=pars[2];
    }
    private static LVec Perceptual(LVec v,LVec derivative)=>new(116*.65*v.Y*derivative.Y,500*(v.X*derivative.X-v.Y*derivative.Y),200*(v.Y*derivative.Y-v.Z*derivative.Z));
    private static void Accumulate(ArrayView<LVec> a,LVec d,LVec derivative,double weight,ArrayView<double> h,ArrayView<double> rhs)
    {
        var q=LocalMemory.Allocate<LVec>(3);for(int k=0;k<3;k++)q[k]=Perceptual(a[k],derivative);var target=Perceptual(d,derivative);
        for(int k=0;k<3;k++){rhs[k]+=weight*q[k].Dot(target);for(int j=0;j<3;j++)h[k*3+j]+=weight*q[k].Dot(q[j]);}
    }
    private static LadderPixel Solve(Query q,ArrayView<LVec> all,ArrayView<double> pars)
    {

        int argb=q.Rgb;double u=q.U,stability=q.Stability;var White=new LVec(pars[4],pars[5],pars[6]);
        var rgb=new LVec(pars[68+((argb>>16)&255)],pars[68+((argb>>8)&255)],pars[68+(argb&255)]);if(rgb.Max<=.003)return default;
        // Carrier weights depend only on design u. Share them across all seven
        // fit views without quantizing position or changing the summation order.
        int first=0,count=30;
        if(pars[601]!=0)
        {
            double divisor=Math.Max(Math.Abs(u),1e-6);
            first=(int)Clamp(Math.Log((pars[569]*.31/divisor)/pars[400])/(2*pars[3]),0,pars[600]-1);
            int last=Math.Min(1+(int)Clamp(Math.Log((pars[540]*.31/divisor)/pars[400])/(2*pars[3]),0,pars[600]-1),(int)pars[600]-1);
            count=last-first+1;
        }
        if(count<1||count>32)return new(float.NaN,0,0);
        var weights=LocalMemory.Allocate<LVec>(32);
        for(int k=0;k<32;k++)weights[k]=default;
        int cached0=-1,cached1=-1;LVec value0=default,value1=default;
        if(pars[601]==0){for(int k=0;k<30;k++)weights[k]=Weights(k,u,pars);}
        else for(int k=0;k<30;k++)
        {
            double desired=pars[540+k]*.31/Math.Max(Math.Abs(u),1e-6);
            double f=Clamp(Math.Log(desired/pars[400])/(2*pars[3]),0,pars[600]-1);int lo=(int)f,hi=Math.Min(lo+1,(int)pars[600]-1);double t=f-lo,share=pars[500+k];
            if(lo<first||hi-first>=32)return new(float.NaN,0,0);
            LVec low=lo==cached0?value0:lo==cached1?value1:Weights(lo,u,pars);
            if(lo!=cached0&&lo!=cached1){cached1=cached0;value1=value0;cached0=lo;value0=low;}
            LVec high=hi==cached0?value0:hi==cached1?value1:Weights(hi,u,pars);
            if(hi!=cached0&&hi!=cached1){cached1=cached0;value1=value0;cached0=hi;value0=high;}
            weights[lo-first]+=low*(share*(1-t));weights[hi-first]+=high*(share*t);
        }
        var a=LocalMemory.Allocate<LVec>(3);Affine(weights,first,count,u,a,out var b,all,pars);
        var xyz=LadderMath.Xyz(rgb);LVec target=new(xyz.X/.9505*White.X*.9,xyz.Y*.9,xyz.Z/1.089*White.Z*.9);
        double tone=b.Y+Math.Max(.9-b.Y,0)*Math.Pow(xyz.Y,.85),lift=Math.Min(8,tone/Math.Max(target.Y,1e-12));var goal=target*lift;
        LVec derivative=new(Derivative(Math.Max(0,goal.X/White.X),pars)/White.X,Derivative(Math.Max(0,goal.Y/White.Y),pars)/White.Y,Derivative(Math.Max(0,goal.Z/White.Z),pars)/White.Z);
        var h=LocalMemory.Allocate<double>(9);var rhs=LocalMemory.Allocate<double>(3);var s=LocalMemory.Allocate<double>(3);for(int k=0;k<9;k++)h[k]=0;for(int k=0;k<3;k++)rhs[k]=0;
        double det=a[0].Dot(a[1].Cross(a[2]));var d=goal-b;
        if(Math.Abs(det)>1e-14){s[0]=Clamp(d.Dot(a[1].Cross(a[2]))/det,0,1);s[1]=Clamp(a[0].Dot(d.Cross(a[2]))/det,0,1);s[2]=Clamp(a[0].Dot(a[1].Cross(d))/det,0,1);}else for(int k=0;k<3;k++)s[k]=.5;
        Accumulate(a,d,derivative,1,h,rhs);
        for(int v=0;v<6;v++){double view=q.View(v);Affine(weights,first,count,view,a,out var bv,all,pars);Accumulate(a,goal-bv,derivative,.25*stability/6,h,rhs);}
        if(pars[601]==0&&(h[0]<1e-12||h[4]<1e-12||h[8]<1e-12))return new(float.NaN,0,0);
        if(pars[601]!=0)for(int k=0;k<3;k++)if(h[k*3+k]==0)s[k]=0;
        for(int iteration=0;iteration<60;iteration++)
        {double change=0;for(int k=0;k<3;k++){double residual=rhs[k];for(int j=0;j<3;j++)residual-=h[k*3+j]*s[j];double next=Clamp(s[k]+residual/Math.Max(h[k*3+k],1e-15),0,1);change=Math.Max(change,Math.Abs(next-s[k]));s[k]=next;}if(change<2e-8)break;}
        double toe=Clamp((rgb.Max-.003)/(.035-.003),0,1);toe=toe*toe*(3-2*toe);
        return new((float)(s[0]*toe),(float)(s[1]*toe),(float)(s[2]*toe));
    }
    private bool disposed;
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            try
            {
                try { DisposePipeline();answers.Dispose();queries.Dispose();parameters.Dispose();response.Dispose(); }
                finally { try { device.Dispose(); } finally { context.Dispose(); } }
            }
            catch(Exception) when(Volatile.Read(ref runtimeFailure) is not null) { }
        }
    }
}
