using System.Diagnostics;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace DiscColorStudio;

// GDI+ serializes rotated high-quality rasterization inside one process. Export
// workers use the same renderer in isolated processes, over private redirected
// pipes. No project or intermediate image is written to disk.
internal static class ExportRasterWorker
{
    internal const string Argument="--export-raster-worker-v1";
    private const int Magic=0x44524331;
    internal static bool Useful(Design d)=>d.Layers.Any(l=>l.Visible&&l.Kind=="image"&&l.Rotation%360!=0&&d.ImageRasterSize(l)<65536&&l.Width*l.Height*Math.Pow(d.ImageRasterSize(l)/120d,2)>4_000_000);
    internal static int Count(Design d,int workers)
    {
        if(!Useful(d))return 0;
        long sources=d.AngleProfileAssets.Values.Sum(b=>(long)b.Length);
        foreach(string id in d.UsedAssetIds)
        {
            byte[] b=d.Assets[id];sources+=b.Length;
            if(b.Length>=24&&b[0]==137&&b[1]==80)sources+=8L*BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(16,4))*BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(20,4));
            else return 0;
        }
        var memory=GC.GetGCMemoryInfo();long free=Math.Max(64L<<20,memory.TotalAvailableMemoryBytes-memory.MemoryLoadBytes);
        long perWorker=ExportImagePool.RenderingScratchBytes(d)+sources+(96L<<20);
        int count=(int)Math.Clamp(Math.Min(workers,free/2/perWorker),1,8);
        return count>1?count:0;
    }
    private static byte[] Bytes(BinaryReader r,int maximum)
    {int size=r.ReadInt32();if(size<0||size>maximum)throw new InvalidDataException("Invalid raster pipe length");var bytes=new byte[size];r.BaseStream.ReadExactly(bytes);return bytes;}
    private static void Bytes(BinaryWriter w,byte[] value){w.Write(value.Length);w.Write(value);}
    internal static int Run()
    {
        using var input=new BinaryReader(Console.OpenStandardInput());using var output=new BinaryWriter(Console.OpenStandardOutput());
        try
        {
            if(input.ReadInt32()!=Magic)throw new InvalidDataException("Invalid raster pipe");
            var d=JsonSerializer.Deserialize<Design>(Bytes(input,8_000_000),Design.Json)??throw new InvalidDataException("Missing raster design");
            int count=input.ReadInt32();if(count<0||count>10000)throw new InvalidDataException("Invalid asset count");
            long total=0;for(int i=0;i<count;i++){string id=input.ReadString();byte[] bytes=Bytes(input,100_000_000);total+=bytes.Length;if(total>400_000_000)throw new InvalidDataException("Raster assets too large");d.Assets.Add(id,bytes);}
            int profiles=input.ReadInt32();if(profiles<0||profiles>16)throw new InvalidDataException("Invalid profile count");
            for(int i=0;i<profiles;i++){string key=input.ReadString();byte[] value=Bytes(input,128_000_000);total+=value.Length;if(total>656_000_000)throw new InvalidDataException("Raster inputs too large");d.AngleProfileAssets.Add(key,value);}
            // The parent validates the job. Here only pipe lengths and requests are validated.
            using var work=new LadderWorkQueue(default,1);using var images=new ExportImagePool(d,work);using var renderer=new Renderer(images);
            output.Write(Magic);output.Flush();
            while(true)
            {
                int index;try{index=input.ReadInt32();}catch(EndOfStreamException){return 0;}if(index==-1)return 0;
                int grid=input.ReadInt32();var crop=new Rectangle(input.ReadInt32(),input.ReadInt32(),input.ReadInt32(),input.ReadInt32());
                if(index<0||index>=d.Layers.Count||grid<1||grid>RasterGrid.Sizes.Max()||crop.Width is <1 or >128||crop.Height is <1 or >128)throw new InvalidDataException("Invalid raster request");
                var p=LadderField.Prepare(d,d.Layers[index],renderer,grid,crop);var bounds=p.Field.Bounds;
                output.Write(0);output.Write(bounds.X);output.Write(bounds.Y);output.Write(bounds.Width);output.Write(bounds.Height);Bytes(output,p.Field.Alpha);output.Write(p.Rgb.Length);output.BaseStream.Write(MemoryMarshal.AsBytes(p.Rgb.AsSpan()));output.Flush();
            }
        }
        catch(Exception e){try{output.Write(-1);output.Write(e.Message);output.Flush();}catch{}return 1;}
    }
    internal sealed class Client(Design design,CancellationToken token):IDisposable
    {
        private Process? process;private BinaryReader? input;private BinaryWriter? output;private CancellationTokenRegistration registration;
        private Task<string>? error;
        internal int? ProcessId=>process?.Id;
        private void Start()
        {
            token.ThrowIfCancellationRequested();
            string assembly=typeof(ExportRasterWorker).Assembly.Location,exe=Path.ChangeExtension(assembly,".exe");
            var info=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};info.ArgumentList.Add(Argument);
            process=Process.Start(info)??throw new IOException("Could not start image sampling worker");
            registration=token.Register(Kill);error=process.StandardError.ReadToEndAsync();
            output=new BinaryWriter(process.StandardInput.BaseStream);input=new BinaryReader(process.StandardOutput.BaseStream);
            output.Write(Magic);Bytes(output,JsonSerializer.SerializeToUtf8Bytes(design,Design.Json));var ids=design.UsedAssetIds.ToArray();output.Write(ids.Length);foreach(string id in ids){output.Write(id);Bytes(output,design.Assets[id]);}output.Write(design.AngleProfileAssets.Count);foreach(var profile in design.AngleProfileAssets){output.Write(profile.Key);Bytes(output,profile.Value);}output.Flush();
            int status=input.ReadInt32();if(status==-1)throw new IOException(input.ReadString());if(status!=Magic)throw new IOException("Invalid image sampling worker response");
        }
        internal LadderField.Prepared Prepare(Layer layer,int grid,Rectangle crop)
        {
            try
            {
                if(process is null)Start();token.ThrowIfCancellationRequested();
                output!.Write(design.Layers.FindIndex(l=>l.Id==layer.Id));output.Write(grid);output.Write(crop.X);output.Write(crop.Y);output.Write(crop.Width);output.Write(crop.Height);output.Flush();
                int status=input!.ReadInt32();if(status==-1)throw new IOException(input.ReadString());if(status!=0)throw new IOException("Invalid image sampling result");
                var bounds=new Rectangle(input.ReadInt32(),input.ReadInt32(),input.ReadInt32(),input.ReadInt32());var expected=Rectangle.Intersect(LayerPreview.Bounds(layer,grid),crop);if(bounds!=expected)throw new IOException("Image sampling bounds changed");
                var field=LadderField.Empty(design,layer,grid,bounds);field.Alpha=Bytes(input,128*128);if(field.Alpha.Length!=field.Bands.Length)throw new IOException("Invalid image coverage length");
                int count=input.ReadInt32();if(count!=0&&count!=field.Bands.Length)throw new IOException("Invalid image colour length");var rgb=new int[count];input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(rgb.AsSpan()));token.ThrowIfCancellationRequested();return new(field,rgb);
            }
            catch(Exception e)when(e is IOException or ObjectDisposedException or InvalidOperationException)
            {token.ThrowIfCancellationRequested();throw new IOException("Image sampling worker failed: "+e.Message,e);}
        }
        private void Kill(){try{if(process is {HasExited:false})process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}}
        public void Dispose()
        {
            registration.Dispose();
            if(process is not null)
            {
                try{if(!process.HasExited){try{output?.Write(-1);output?.Flush();}catch(IOException){}if(!process.WaitForExit(1000)){Kill();process.WaitForExit(5000);}}}finally
                {
                    try{input?.Dispose();}catch(IOException){}
                    // A cancelled or failed child closes its pipe before buffered
                    // parent writes are flushed. Preserve the original operation result.
                    try{output?.Dispose();}catch(IOException){}
                    process.Dispose();process=null;
                }
            }
        }
    }
}
