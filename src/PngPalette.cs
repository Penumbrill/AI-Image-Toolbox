using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace QQImageSwitch
{
    // Partition occupied RGB bins by weighted variance. Keeping the original
    // bin index per pixel lets smaller palettes reuse the same histogram.
    sealed class PngPalette
    {
        readonly int width,height;
        readonly ushort[] pixels;
        readonly int[] count=new int[32768];
        readonly long[][] sums={new long[32768],new long[32768],new long[32768]};
        int used;
        internal PngPalette(int w,int h){width=w;height=h;pixels=new ushort[w*h];}
        internal bool Add(byte[] row,int stride)
        {
            for(int i=1;i<row.Length;i+=stride)
            {
                if(stride==4&&row[i+3]!=255)return false;
                int key=(row[i]>>3)*1024+(row[i+1]>>3)*32+(row[i+2]>>3);
                pixels[used++]=(ushort)key;count[key]++;
                for(int c=0;c<3;c++)sums[c][key]+=row[i+c];
            }
            return true;
        }
        sealed class Box
        {
            internal List<int> keys;
            internal int axis,cut;
            internal double score;
            internal byte[] rgb=new byte[3];
        }
        Box Measure(List<int> keys)
        {
            var box=new Box{keys=keys};
            for(int c=0;c<3;c++)
            {
                long weight=0,sum=0,squares=0,actual=0;
                foreach(int key in keys)
                {
                    long value=(key>>(10-5*c))&31;
                    weight+=count[key];sum+=value*count[key];squares+=value*value*count[key];actual+=sums[c][key];
                }
                box.rgb[c]=(byte)((actual+weight/2)/weight);
                double variance=(squares-sum*(double)sum/weight)*(c==1?1.5:c==0?1.0:.75);
                if(variance>box.score){box.score=variance;box.axis=10-5*c;box.cut=(int)(sum/weight);}
            }
            return box;
        }
        internal byte[] Compress(List<Codec.Chunk> chunks,byte[] best,int target,CancellationToken token)
        {
            var boxes=new List<Box>{Measure(Enumerable.Range(0,count.Length).Where(k=>count[k]>0).ToList())};
            var levels=new List<Box[]>();
            while(true)
            {
                if(boxes.Count>=16&&(boxes.Count&(boxes.Count-1))==0)levels.Add(boxes.ToArray());
                if(boxes.Count==256)break;
                var box=boxes.OrderByDescending(b=>b.score).First();
                if(box.score<=0){if(levels.Count==0||levels.Last().Length!=boxes.Count)levels.Add(boxes.ToArray());break;}
                var left=new List<int>();var right=new List<int>();
                foreach(int key in box.keys)(((key>>box.axis)&31)<=box.cut?left:right).Add(key);
                boxes.Remove(box);boxes.Add(Measure(left));boxes.Add(Measure(right));
            }
            levels.Reverse();
            foreach(var level in levels)
            {
                token.ThrowIfCancellationRequested();
                byte[] candidate=Write(chunks,level,token);
                if(candidate.Length<best.Length)best=candidate;
                if(best.Length<=target)break;
            }
            return best;
        }
        byte[] Write(List<Codec.Chunk> chunks,Box[] boxes,CancellationToken token)
        {
            var map=new byte[count.Length];var palette=new byte[boxes.Length*3];
            for(int i=0;i<boxes.Length;i++)
            {
                foreach(int k in boxes[i].keys)map[k]=(byte)i;
                Buffer.BlockCopy(boxes[i].rgb,0,palette,i*3,3);
            }
            using(var output=new MemoryStream())
            using(var coded=new MemoryStream())
            {
                output.Write(new byte[]{137,80,78,71,13,10,26,10},0,8);
                byte[] header=(byte[])chunks[0].Data.Clone();header[9]=3;bool packed=boxes.Length<=16;if(packed)header[8]=4;
                Codec.WriteChunk(output,"IHDR",header);
                foreach(var c in chunks)if(c.Type=="iCCP"||c.Type=="sRGB"||c.Type=="gAMA"||c.Type=="cHRM"||c.Type=="pHYs"||c.Type=="eXIf")
                    Codec.WriteChunk(output,c.Type,c.Data);
                Codec.WriteChunk(output,"PLTE",palette);
                byte[] row=new byte[(packed?(width+1)/2:width)+1];uint a=1,b=0;
                coded.WriteByte(120);coded.WriteByte(156);
                using(var zip=new DeflateStream(coded,CompressionLevel.Optimal,true))
                    for(int y=0;y<height;y++)
                    {
                        token.ThrowIfCancellationRequested();
                        if(packed)
                        {
                            for(int x=0;x<width;x+=2)
                                row[x/2+1]=(byte)((map[pixels[y*width+x]]<<4)|(x+1<width?map[pixels[y*width+x+1]]:0));
                        }
                        else for(int x=0;x<width;x++)row[x+1]=map[pixels[y*width+x]];
                        ImageCompression.UpdateSum(row,ref a,ref b);zip.Write(row,0,row.Length);
                    }
                coded.WriteByte((byte)(b>>8));coded.WriteByte((byte)b);
                coded.WriteByte((byte)(a>>8));coded.WriteByte((byte)a);
                Codec.WriteChunk(output,"IDAT",coded.ToArray());Codec.WriteChunk(output,"IEND",new byte[0]);
                return output.ToArray();
            }
        }
    }
}
