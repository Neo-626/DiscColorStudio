using ILGPU;using System.Drawing.Imaging;using System.Drawing.Drawing2D;using System.Runtime.InteropServices;
namespace DiscColorStudio;
public static class CudaRasterOps {
 public struct Plan{public int Sw,Sh,Dw,Dh,Vertical,Step,Origin;}
 public struct Warp{public int Sw,Sh,W,H;public long A,B,C,D,Ox,Oy;public float M11,M12,M21,M22,Tx,Ty;public int CropY;public double Contrast,Offset;}
 static int Clamp(int x)=>Math.Min(255,Math.Max(0,x));
 static int Flip(int x,int n){int k=x%(2*n);if(k<0)k+=2*n;return k<n?k:2*n-1-k;}
 static double Integral(double t){double s=t<0?-1:1,x=Math.Abs(t);if(x>=2)return .5*s;if(x<=1)return s*(x+x*x*x*(x/4-2d/3));return s*(-x*x*x*x/4+5*x*x*x/3-4*x*x+4*x-5d/6);}
 static double Weight(double t,double width)=> (Integral(t+width/2)-Integral(t-width/2))/width;
 internal static void Scale(Index1D k,ArrayView<int> src,ArrayView<int> dst,ArrayView<int> table,Plan p){int x=k%p.Dw,y=k/p.Dw;int step=p.Step;long coord=(long)(p.Vertical!=0?y:x)*step+p.Origin;int center=(int)(coord>>16),r=0,g=0,b=0;
 for(int j=center-3;j<=center+3;j++){long t=((long)j<<16)-coord;int hi=Math.Max(0,Math.Min(1024,(int)((t+32768)>>9)+512)),lo=Math.Max(0,Math.Min(1024,(int)((t-32768)>>9)+512));int w=table[hi]-table[lo];int sx=p.Vertical!=0?x:Flip(j,p.Sw),sy=p.Vertical!=0?Flip(j,p.Sh):y,c=src[sy*p.Sw+sx];r+=((c>>16)&255)*w;g+=((c>>8)&255)*w;b+=(c&255)*w;}dst[k]=unchecked((int)0xff000000)|(Clamp((r+32768)>>16)<<16)|(Clamp((g+32768)>>16)<<8)|Clamp((b+32768)>>16);}

 static double Cubic(double t){double x=Math.Abs(t);return x<1?(1.5*x-2.5)*x*x+1:x<2?((-.5*x+2.5)*x-4)*x+2:0;}
 internal static int SamplePixel(int k,ArrayView<int> src,Warp p){int x=k%p.W,y=k/p.W;float startX=(float)(y*p.M21)+p.Tx,startY=(float)(y*p.M22)+p.Ty;float endX=(float)((float)(y*p.M21)+(float)(p.W*p.M11))+p.Tx,endY=(float)((float)(p.W*p.M12)+(float)(y*p.M22))+p.Ty;long xf=(long)Math.Floor((double)(startX*65536)+.5)+x*(long)Math.Floor((double)((endX-startX)*65536/p.W)+.5),yf=(long)Math.Floor((double)(startY*65536)+.5)+x*(long)Math.Floor((double)((endY-startY)*65536/p.W)+.5)+((long)p.CropY<<16);int ix=(int)(xf>>16),iy=(int)(yf>>16);double fx=((xf&65535)>>10)/64d,fy=((yf&65535)>>10)/64d;double r=0,g=0,b=0;
 for(int dx=-1;dx<=2;dx++){double rr=0,gg=0,bb=0;for(int dy=-1;dy<=2;dy++){double w=Math.Floor(Cubic(fy-dy)*65536+.5)/65536;int c=src[Flip(iy+dy,p.Sh)*p.Sw+Flip(ix+dx,p.Sw)];rr+=((c>>16)&255)*w;gg+=((c>>8)&255)*w;bb+=(c&255)*w;}double wx=Math.Floor(Cubic(fx-dx)*65536+.5)/65536;r+=Clamp((int)Math.Floor(rr))*wx;g+=Clamp((int)Math.Floor(gg))*wx;b+=Clamp((int)Math.Floor(bb))*wx;}
 return unchecked((int)0xff000000)|(Tone(r,p)<<16)|(Tone(g,p)<<8)|Tone(b,p);}


 static PointF[] OffsetPoints(int width,int height,PointF[] points){using var original=new Matrix(new RectangleF(0,0,width,height),points);var e=original.Elements;e[4]+=(e[2]*.5f+e[0]*.5f);e[5]+=(e[1]*.5f+e[3]*.5f);using var shifted=new Matrix(e[0],e[1],e[2],e[3],e[4],e[5]);PointF[] p=[new(-.5f,-.5f),new(width-.5f,-.5f),new(-.5f,height-.5f)];shifted.TransformPoints(p);return p;}
 internal static (Plan Horizontal,Plan Vertical) ScalePlans(int sw,int sh,int dw,int dh){var src=new RectangleF(-.5f,-.5f,sw,sh);PointF[] dst=[new(0,0),new(dw,0),new(0,dh)];using var m=new Matrix(src,dst);PointF[] edges=[new(src.Left,src.Top),new(src.Right,src.Top),new(src.Left,src.Bottom)];m.TransformPoints(edges);float rx=sw/(edges[1].X-edges[0].X),ry=sh/(edges[2].Y-edges[0].Y);return(new Plan{Sw=sw,Sh=sh,Dw=dw,Dh=sh,Step=(int)Math.Floor(rx*65536d+.5),Origin=(int)Math.Floor((-.5f-edges[0].X*rx)*65536d+.5)},new Plan{Sw=dw,Sh=sh,Dw=dw,Dh=dh,Vertical=1,Step=(int)Math.Floor(ry*65536d+.5),Origin=(int)Math.Floor((-.5f-edges[0].Y*ry)*65536d+.5)});}
 internal static Warp Geometry(Layer l,RasterRegion region,int sw,int sh,int nw,int nh,int width,int height,float dw,float dh){
  var rect=new RectangleF(-dw/2,-dh/2,dw,dh);PointF[] points=[new(rect.Left,rect.Top),new(rect.Right,rect.Top),new(rect.Left,rect.Bottom)];
  points=OffsetPoints(sw,sh,points);points=OffsetPoints(nw,nh,points);
  using var imageMatrix=new Matrix(new RectangleF(-.5f,-.5f,nw,nh),points);
  using var world=new Matrix();world.Translate((float)((l.X+60)/region.Step-region.Bounds.X)-.5f,(float)((l.Y+60)/region.Step-region.Bounds.Y)-.5f);world.Rotate((float)l.Rotation);
  using var inverseWorld=world.Clone();inverseWorld.Invert();using var full=imageMatrix.Clone();full.Multiply(world,MatrixOrder.Append);full.Multiply(inverseWorld,MatrixOrder.Append);full.Invert();
  PointF[] visible=[new(0,0),new(width,0),new(0,height),new(width,height)];inverseWorld.TransformPoints(visible);var bounds=RectangleF.FromLTRB(visible.Min(p=>p.X),visible.Min(p=>p.Y),visible.Max(p=>p.X),visible.Max(p=>p.Y));
  PointF[] extent=[new(bounds.Left,bounds.Top),new(bounds.Right,bounds.Top),new(bounds.Left,bounds.Bottom),new(bounds.Right,bounds.Bottom)];full.TransformPoints(extent);
  float top=Math.Max(-.5f,extent.Min(p=>p.Y)-3),bottom=Math.Min(nh-.5f,extent.Max(p=>p.Y)+3);var source=new RectangleF(-.5f,top,nw,bottom-top);points=[new(source.Left,source.Top),new(source.Right,source.Top),new(source.Left,source.Bottom)];full.Invert();full.TransformPoints(points);
  int crop=Math.Max(0,(int)Math.Floor(top)-1);source.Y-=crop;using var sampling=new Matrix(source,points);sampling.Multiply(world,MatrixOrder.Append);sampling.Invert();var e=sampling.Elements;
  return new Warp{Sw=nw,Sh=nh,W=width,H=height,Contrast=1,Offset=0,M11=e[0],M12=e[1],M21=e[2],M22=e[3],Tx=e[4],Ty=e[5],CropY=crop,Ox=(long)(e[4]*262144),Oy=(long)((e[5]+crop)*262144)};
 }

 static int Tone(double x,Warp p)=>Clamp((int)(Clamp((int)Math.Floor(x))*p.Contrast+p.Offset*255));
 internal static int[] Read(Bitmap b){var a=new int[b.Width*b.Height];var d=b.LockBits(new(0,0,b.Width,b.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);try{for(int y=0;y<b.Height;y++)Marshal.Copy(d.Scan0+y*d.Stride,a,y*b.Width,b.Width);}finally{b.UnlockBits(d);}return a;}
    internal static Bitmap ToneImage(Bitmap input,float contrast,float offset)
    {
        var output=new Bitmap(input.Width,input.Height,PixelFormat.Format32bppArgb);
        try
        {
            using var g=Graphics.FromImage(output);g.CompositingMode=CompositingMode.SourceCopy;
            g.InterpolationMode=InterpolationMode.NearestNeighbor;g.PixelOffsetMode=PixelOffsetMode.Half;
            using var attributes=new ImageAttributes();attributes.SetColorMatrix(new ColorMatrix(new float[][]{
                [contrast,0,0,0,0],[0,contrast,0,0,0],[0,0,contrast,0,0],[0,0,0,1,0],[offset,offset,offset,0,1]}));
            g.DrawImage(input,new Rectangle(0,0,input.Width,input.Height),0,0,input.Width,input.Height,GraphicsUnit.Pixel,attributes);
            return output;
        }
        catch{output.Dispose();throw;}
    }


}
