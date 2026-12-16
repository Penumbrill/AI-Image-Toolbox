using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace QQImageSwitch
{
    static class ImageCompression
    {
        // Work on unassociated PNG samples. Going through a bitmap would round
        // transparent RGB values, expand indexed colors and truncate 16-bit data.
        static int Predict(int filter,int a,int b,int c)
        {
            if(filter==0)return 0;
            if(filter==1)return a;
            if(filter==2)return b;
            if(filter==3)return (a+b)/2;
            int p=a+b-c,x=Math.Abs(p-a),y=Math.Abs(p-b),z=Math.Abs(p-c);
            return x<=y&&x<=z?a:y<=z?b:c;
        }
        internal static void UpdateSum(byte[] row,ref uint a,ref uint b)
        {
            for(int i=0;i<row.Length;)
            {
                int end=Math.Min(i+5552,row.Length);
                for(;i<end;i++){a+=row[i];b+=a;}
                a%=65521;b%=65521;
            }
        }
        static byte[] Optimize(byte[] source,int mode,CancellationToken token)
        {
            var chunks=Codec.Parse(source);
            var h=chunks[0].Data;
            if(chunks.Any(c=>c.Type=="acTL")||h[12]!=0)
                throw new InvalidDataException(L.T("跳过动画或交错 PNG。"));
            int w=(int)Codec.Read32(h,0),height=(int)Codec.Read32(h,4);
            int channels=h[9]==0||h[9]==3?1:h[9]==2?3:h[9]==4?2:h[9]==6?4:0;
            if(channels==0||h[8]<1||h[8]>16)throw new InvalidDataException("PNG");
            int bits=channels*h[8],stride=(bits+7)/8,n=(bits*w+7)/8;
            int step=h[8]==8&&(h[9]==6||h[9]==2)&&!chunks.Any(c=>c.Type=="tRNS")?(mode==1?4:mode==2?8:1):1;
            var palette=mode==2&&step>1?new PngPalette(w,height):null;
            var row=new byte[n+1];var previous=new byte[n+1];var priorOutput=new byte[n+1];
            var best=new byte[n+1];var trial=new byte[n+1];
            uint a=1,b=0,oa=1,ob=0;
            using(var data=new MemoryStream())
            using(var coded=new MemoryStream())
            using(var result=new MemoryStream())
            {
                foreach(var c in chunks)if(c.Type=="IDAT")data.Write(c.Data,0,c.Data.Length);
                if(data.Length<6)throw new InvalidDataException("IDAT");
                byte[] z=data.GetBuffer();
                uint expected=Codec.Read32(z,(int)data.Length-4);
                coded.WriteByte(120);coded.WriteByte(156);
                using(var input=new DeflateStream(new MemoryStream(z,2,(int)data.Length-6),CompressionMode.Decompress))
                using(var output=new DeflateStream(coded,CompressionLevel.Optimal,true))
                {
                    for(int y=0;y<height;y++)
                    {
                        token.ThrowIfCancellationRequested();
                        for(int pos=0;pos<row.Length;)
                        {
                            int read=input.Read(row,pos,row.Length-pos);
                            if(read==0)throw new EndOfStreamException();
                            pos+=read;
                        }
                        if(row[0]>4)throw new InvalidDataException("PNG filter");
                        UpdateSum(row,ref a,ref b);
                        for(int x=1;x<=n;x++)
                            row[x]=unchecked((byte)(row[x]+Predict(row[0],x>stride?row[x-stride]:0,previous[x],x>stride?previous[x-stride]:0)));
                        Buffer.BlockCopy(row,0,previous,0,n+1);
                        if(palette!=null&&!palette.Add(row,stride))palette=null;
                        if(step>1)for(int x=1;x<=n;x++)if((x-1)%stride<3)
                            row[x]=(byte)Math.Min(255,(row[x]+step/2)/step*step);
                        long lowest=long.MaxValue;
                        for(byte f=0;f<5;f++)
                        {
                            long score=0;trial[0]=f;
                            for(int x=1;x<=n;x++)
                            {
                                int pred=Predict(f,x>stride?row[x-stride]:0,priorOutput[x],x>stride?priorOutput[x-stride]:0);
                                trial[x]=unchecked((byte)(row[x]-pred));
                                score+=Math.Abs((int)unchecked((sbyte)trial[x]));
                            }
                            if(score<lowest){lowest=score;var swap=best;best=trial;trial=swap;}
                        }
                        UpdateSum(best,ref oa,ref ob);output.Write(best,0,n+1);
                        var old=priorOutput;priorOutput=row;row=old;
                    }
                    if(input.ReadByte()!=-1||expected!=((b<<16)|a))throw new InvalidDataException("PNG checksum");
                }
                coded.WriteByte((byte)(ob>>8));coded.WriteByte((byte)ob);
                coded.WriteByte((byte)(oa>>8));coded.WriteByte((byte)oa);
                result.Write(source,0,8);
                bool written=false;
                foreach(var c in chunks)
                {
                    if(c.Type=="IDAT")
                    {
                        if(written)continue;
                        written=true;
                        byte[] selected=coded.Length<data.Length?coded.ToArray():data.ToArray();
                        Codec.WriteChunk(result,"IDAT",selected);
                    }
                    else if(c.Type!="tEXt"&&c.Type!="zTXt"&&c.Type!="iTXt"&&c.Type!="tIME")
                        Codec.WriteChunk(result,c.Type,c.Data);
                }
                byte[] candidate=result.ToArray();
                if(palette!=null&&candidate.Length>source.Length/4)
                    candidate=palette.Compress(chunks,candidate,source.Length/4,token);
                return candidate;
            }
        }
        static int Orientation(Image image)
        {
            if(!image.PropertyIdList.Contains(0x112))return 1;
            return image.GetPropertyItem(0x112).Value[0];
        }
        static byte[] Jpeg(byte[] source,Bitmap image,int mode,CancellationToken token)
        {
            var clean=ImageTools.CleanJpeg(source);
            if(mode==0||clean.Length<=source.Length/4)return clean;
            foreach(int quality in mode==1?new[]{88}:new[]{88,78,65,50,35,22})
            {
                token.ThrowIfCancellationRequested();
                byte[] next=Recode(image,quality,token);
                if(next.Length<clean.Length)clean=next;
                if(clean.Length<=source.Length/4)break;
            }
            return clean;
        }
        static byte[] Recode(Bitmap image,int quality,CancellationToken token)
        {
            int rotation=Orientation(image);
            using(var encoded=new MemoryStream())
            {
                Obfuscation.Encode(image,encoded,quality,token);
                if(rotation>1)
                {
                    byte[] exif=ImageTools.OrientationExif(rotation);
                    using(var tagged=new MemoryStream())
                    {
                        byte[] prefix={255,216,255,225,0,(byte)(exif.Length+8),69,120,105,102,0,0};
                        tagged.Write(prefix,0,prefix.Length);tagged.Write(exif,0,exif.Length);
                        encoded.Position=2;encoded.CopyTo(tagged);
                        return tagged.ToArray();
                    }
                }
                return encoded.ToArray();
            }
        }
        internal static string Compress(string path,string directory,int mode,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string ext=Path.GetExtension(path),lower=ext.ToLowerInvariant();
            byte[] source=ImageTools.Read(path),result;
            using(var stream=new MemoryStream(source))
            using(var image=new Bitmap(stream))
            {
                Codec.CheckSize(image.Width,image.Height);
                if(lower==".png"&&image.RawFormat.Guid==ImageFormat.Png.Guid)result=Optimize(source,mode,token);
                else if((lower==".jpg"||lower==".jpeg")&&image.RawFormat.Guid==ImageFormat.Jpeg.Guid)
                    result=Jpeg(source,image,mode,token);
                else throw new InvalidDataException(L.T("请选择格式与扩展名相符的 PNG 或 JPG。"));
                token.ThrowIfCancellationRequested();
                if(result.Length>=source.Length)return null;
                using(var output=new MemoryStream(result))
                using(var check=Image.FromStream(output,false,true))
                    if(check.Size!=image.Size||check.RawFormat.Guid!=image.RawFormat.Guid||Orientation(check)!=Orientation(image))
                        throw new InvalidDataException(L.T("尺寸、格式或方向校验失败。"));
            }
            string target=ImageTools.Unique(directory,path,"_compressed",ext);
            string temp=Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
            try{File.WriteAllBytes(temp,result);token.ThrowIfCancellationRequested();File.Move(temp,target);return target;}
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }
}
