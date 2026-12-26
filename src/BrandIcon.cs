using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Diskly;

// Render the same vector at native pixel sizes for Explorer and the notification area.
internal static class BrandIcon
{
    internal static System.Drawing.Icon Small(ImageSource image)
    {
        using var buffer=new MemoryStream();
        Write(image,buffer,[16,20,24,32,40,48,64]);
        buffer.Position=0;
        using var icon=new System.Drawing.Icon(buffer,System.Windows.Forms.SystemInformation.SmallIconSize);
        return (System.Drawing.Icon)icon.Clone();
    }

    internal static void Write(ImageSource image,Stream stream,int[] sizes)
    {
        using var output=new BinaryWriter(stream,System.Text.Encoding.UTF8,leaveOpen:true);
        output.Write((short)0);
        output.Write((short)1);
        output.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        using var images = new MemoryStream();
        foreach (var size in sizes)
        {
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen()) context.DrawImage(image, new Rect(0,0,size,size));
            var bitmap = new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var buffer = new MemoryStream();
            png.Save(buffer);
            output.Write((byte)size);
            output.Write((byte)size);
            output.Write((short)0);
            output.Write((short)1);
            output.Write((short)32);
            output.Write((int)buffer.Length);
            output.Write(offset + (int)images.Length);
            buffer.WriteTo(images);
        }
        output.Write(images.ToArray());
    }
}
