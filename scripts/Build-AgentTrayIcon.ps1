[CmdletBinding()]
param(
    [string]$OutputPath,
    [string]$PreviewDirectory
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$OutputPath) { $OutputPath = Join-Path $repo 'src\FocusApp.Agent\Assets\tray.ico' }
$source = Join-Path $repo 'src\FocusApp.Desktop\Assets\Icons\Common\logo01.ico'
Add-Type -AssemblyName System.Drawing
if (!('FocusTrayIconBuilder' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

public static class FocusTrayIconBuilder
{
    public static Dictionary<int,Bitmap> Read(string path)
    {
        var data=File.ReadAllBytes(path); var frames=new Dictionary<int,Bitmap>();
        if(BitConverter.ToUInt16(data,2)!=1)throw new InvalidDataException("Not an ICO");
        for(int n=0;n<BitConverter.ToUInt16(data,4);n++)
        {
            int entry=6+16*n,size=data[entry]==0?256:data[entry];
            int length=(int)BitConverter.ToUInt32(data,entry+8),offset=(int)BitConverter.ToUInt32(data,entry+12);
            var single=new byte[22+length];Array.Copy(data,0,single,0,6);single[4]=1;single[5]=0;
            Array.Copy(data,entry,single,6,16);Array.Copy(BitConverter.GetBytes(22),0,single,18,4);Array.Copy(data,offset,single,22,length);
            if(data[offset]==137 && data[offset+1]==80)
            {using(var stream=new MemoryStream(data,offset,length))using(var bitmap=new Bitmap(stream))frames[size]=new Bitmap(bitmap);}
            else {using(var stream=new MemoryStream(single))using(var icon=new Icon(stream,size,size))frames[size]=icon.ToBitmap();}
        }
        return frames;
    }
    static bool Orange(Color c){return c.R>170 && c.R-c.B>2 && c.G>c.B;}
    public static Rectangle Bounds(Bitmap image)
    {
        int l=image.Width,t=image.Height,r=-1,b=-1;
        for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
        {var c=image.GetPixel(x,y);if(c.A>128 && c.R>170 && c.R-c.B>40 && c.R-c.G>10){l=Math.Min(l,x);t=Math.Min(t,y);r=Math.Max(r,x);b=Math.Max(b,y);}}
        return Rectangle.FromLTRB(l,t,r+1,b+1);
    }
    public static void Build(string source,string output,string previews)
    {
        var originals=Read(source);var master=originals[256];var bounds=Bounds(master);
        var layer=new Bitmap(256,256,PixelFormat.Format32bppArgb);
        // Recover the original orange artwork over its neutral #F7F7F7 plate.
        // This is a deterministic scale of existing artwork, not a redraw.
        for(int y=0;y<256;y++)for(int x=0;x<256;x++)
        {
            var c=master.GetPixel(x,y);if(!Orange(c))continue;
            double a=Math.Max(0,Math.Min(1,(247.0-c.B)/247.0));if(a<=0)continue;
            int red=Clamp((c.R-247*(1-a))/a),green=Clamp((c.G-247*(1-a))/a);
            layer.SetPixel(x,y,Color.FromArgb(Clamp(c.A*a),red,green,0));
        }
        var sizes=new[]{16,20,24,32,40,48,64,96,128,256};var images=new List<byte[]>();
        if(!String.IsNullOrEmpty(previews))Directory.CreateDirectory(previews);
        foreach(int size in sizes)
        {
            var old=originals[size];var result=new Bitmap(size,size,PixelFormat.Format32bppArgb);
            var oldInk=Bounds(old);oldInk.Inflate(size>=64?3:1,size>=64?3:1);
            for(int y=0;y<size;y++)for(int x=0;x<size;x++)
            {var c=old.GetPixel(x,y);result.SetPixel(x,y,Orange(c)||oldInk.Contains(x,y)?Color.FromArgb(c.A,247,247,247):c);}
            var scaled=new Bitmap(size,size,PixelFormat.Format32bppArgb);
            float factor=size/256f,scale=1.12f,cx=(bounds.Left+bounds.Width/2f)*factor,cy=(bounds.Top+bounds.Height/2f)*factor;
            using(var g=Graphics.FromImage(scaled))
            {
                g.CompositingQuality=CompositingQuality.HighQuality;g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(layer,new RectangleF(cx-cx*scale,cy-cy*scale,size*scale,size*scale),new RectangleF(0,0,256,256),GraphicsUnit.Pixel);
            }
            for(int y=0;y<size;y++)for(int x=0;x<size;x++)
            {
                var ink=scaled.GetPixel(x,y);var plate=result.GetPixel(x,y);var alpha=old.GetPixel(x,y).A;
                // Slight coverage compensation keeps the 16/20/24px arch legible.
                double a=Math.Min(1,ink.A/255.0*(size<=24?1.04:1.0));
                if(a>.5 && alpha<240)throw new InvalidDataException("Logo intersects plate edge at "+size);
                // Preserve the original antialiased plate perimeter pixel for pixel.
                if(alpha<250){result.SetPixel(x,y,old.GetPixel(x,y));continue;}
                result.SetPixel(x,y,Color.FromArgb(alpha,Clamp(ink.R*a+plate.R*(1-a)),Clamp(ink.G*a+plate.G*(1-a)),Clamp(ink.B*a+plate.B*(1-a))));
            }
            if(!String.IsNullOrEmpty(previews)){old.Save(Path.Combine(previews,"before-"+size+".png"),ImageFormat.Png);result.Save(Path.Combine(previews,"after-"+size+".png"),ImageFormat.Png);}
            using(var png=new MemoryStream()){result.Save(png,ImageFormat.Png);images.Add(png.ToArray());}
            Console.WriteLine("{0}: orange {1}x{2} -> {3}x{4}; plate alpha unchanged",size,Bounds(old).Width,Bounds(old).Height,Bounds(result).Width,Bounds(result).Height);
            scaled.Dispose();result.Dispose();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
        using(var writer=new BinaryWriter(File.Create(output)))
        {
            writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)sizes.Length);int offset=6+16*sizes.Length;
            for(int n=0;n<sizes.Length;n++)
            {writer.Write((byte)(sizes[n]==256?0:sizes[n]));writer.Write((byte)(sizes[n]==256?0:sizes[n]));writer.Write((byte)0);writer.Write((byte)0);writer.Write((ushort)1);writer.Write((ushort)32);writer.Write(images[n].Length);writer.Write(offset);offset+=images[n].Length;}
            foreach(var png in images)writer.Write(png);
        }
        layer.Dispose();foreach(var image in originals.Values)image.Dispose();
    }
    static int Clamp(double value){return (int)Math.Max(0,Math.Min(255,Math.Round(value)));}
}
'@ -ReferencedAssemblies System.Drawing
}
[FocusTrayIconBuilder]::Build($source,[IO.Path]::GetFullPath($OutputPath),$PreviewDirectory)
Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256
