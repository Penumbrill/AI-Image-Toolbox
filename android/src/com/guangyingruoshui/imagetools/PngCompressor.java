package com.guangyingruoshui.imagetools;

import java.io.*;
import java.util.*;
import java.util.zip.*;

// Preserve native PNG sample depth and unassociated alpha, without Bitmap rounding.
final class PngCompressor {
    private static int predict(int f,int a,int b,int c) {
        if(f==0)return 0;
        if(f==1)return a;
        if(f==2)return b;
        if(f==3)return (a+b)/2;
        int p=a+b-c,x=Math.abs(p-a),y=Math.abs(p-b),z=Math.abs(p-c);
        return x<=y&&x<=z?a:y<=z?b:c;
    }
    private static final class Chunk {
        String type;
        long start,length;
        Chunk(String type,long start,long length){this.type=type;this.start=start;this.length=length;}
    }
    private static void transfer(RandomAccessFile f,long n,OutputStream out,CRC32 crc,Files.Job job)throws IOException {
        byte[] buffer=new byte[32768];
        while(n>0){
            job.check();int size=(int)Math.min(buffer.length,n);
            f.readFully(buffer,0,size);
            if(out!=null)out.write(buffer,0,size);
            if(crc!=null)crc.update(buffer,0,size);
            n-=size;
        }
    }
    private static void emit(RandomAccessFile input,List<Chunk> chunks,File data,File result,byte[] palette,Files.Job job)throws IOException {
        try(OutputStream out=new BufferedOutputStream(new FileOutputStream(result))){
            out.write(Files.PNG);
            boolean written=false;
            for(Chunk c:chunks){
                job.check();
                if(c.type.equals("IDAT")){
                    if(written)continue;
                    written=true;
                    if(palette!=null)Files.chunk(out,"PLTE",palette);
                    try(RandomAccessFile z=new RandomAccessFile(data,"r")){
                        while(z.getFilePointer()<z.length()){
                            job.check();
                            Files.chunk(out,"IDAT",Files.read(z,(int)Math.min(262144,z.length()-z.getFilePointer())));
                        }
                    }
                }else if(palette!=null&&c.type.equals("IHDR")){
                    input.seek(c.start+8);byte[] header=Files.read(input,13);header[9]=3;if(palette.length<=48)header[8]=4;
                    Files.chunk(out,"IHDR",header);
                }else if(palette==null||Arrays.asList("iCCP","sRGB","gAMA","cHRM","pHYs","eXIf","IEND").contains(c.type)){
                    input.seek(c.start);transfer(input,c.length+12,out,null,job);
                }
            }
        }
    }
    static void compress(File input,File target,int mode,Files.Job job)throws IOException {
        File dir=target.getParentFile(),raw=Files.temp(dir),coded=null,trial=null;
        try(RandomAccessFile f=new RandomAccessFile(input,"r")){
            coded=Files.temp(dir);
            if(!Arrays.equals(Files.read(f,8),Files.PNG))throw new IOException("PNG");
            List<Chunk> chunks=new ArrayList<>();
            byte[] header=null;
            try(OutputStream data=new BufferedOutputStream(new FileOutputStream(raw))){
                while(true){
                    job.check();long start=f.getFilePointer(),length=f.readInt()&0xffffffffL;
                    Files.range(f.getFilePointer(),length+8,f.length());
                    byte[] type=Files.read(f,4);String name=new String(type,Files.LATIN);
                    if(name.equals("acTL"))throw new IOException("跳过动画 PNG / Animated PNG skipped");
                    if(header==null){
                        if(!name.equals("IHDR")||length!=13)throw new IOException("IHDR");
                        header=Files.read(f,13);f.seek(start+8);
                    }
                    if(chunks.size()>65536)throw new IOException("Too many PNG chunks");
                    if(!Arrays.asList("tEXt","zTXt","iTXt","tIME").contains(name))chunks.add(new Chunk(name,start,length));
                    CRC32 crc=new CRC32();crc.update(type);
                    transfer(f,length,name.equals("IDAT")?data:null,crc,job);
                    if((int)crc.getValue()!=f.readInt())throw new IOException("PNG CRC");
                    if(name.equals("IEND"))break;
                }
            }
            int w=(int)Files.be(header,0,4),h=(int)Files.be(header,4,4),depth=header[8],type=header[9];
            int channels=type==0||type==3?1:type==2?3:type==4?2:type==6?4:0;
            if(w<1||h<1||w>8192||h>8192||(long)w*h>32000000||depth<1||depth>16||channels==0||header[12]!=0)
                throw new IOException("跳过超限或交错 PNG / Oversized or interlaced PNG skipped");
            boolean rgb=depth==8&&(type==2||type==6);
            for(Chunk c:chunks)if(c.type.equals("tRNS"))rgb=false;
            int stride=(channels*depth+7)/8,n=(channels*depth*w+7)/8,step=rgb?(mode==2?8:mode==1?4:1):1;
            Palette palette=step>1&&mode==2&&w*(long)h*2+8388608<Runtime.getRuntime().maxMemory()/2?new Palette(w,h):null;
            byte[] row=new byte[n],previous=new byte[n],priorOutput=new byte[n],best=new byte[n],scratch=new byte[n];
            Deflater deflater=new Deflater(9);
            try(DataInputStream in=new DataInputStream(new InflaterInputStream(new BufferedInputStream(new FileInputStream(raw))));
                DeflaterOutputStream out=new DeflaterOutputStream(new FileOutputStream(coded),deflater,65536)){
                for(int y=0;y<h;y++){
                    job.check();int filter=in.readUnsignedByte();
                    if(filter>4)throw new IOException("PNG filter");
                    in.readFully(row);
                    for(int x=0;x<n;x++)row[x]+=predict(filter,x>=stride?row[x-stride]&255:0,previous[x]&255,x>=stride?previous[x-stride]&255:0);
                    System.arraycopy(row,0,previous,0,n);
                    if(palette!=null&&!palette.add(row,stride))palette=null;
                    if(step>1)for(int x=0;x<n;x++)if(x%stride<3)row[x]=(byte)Math.min(255,((row[x]&255)+step/2)/step*step);
                    int min=Integer.MAX_VALUE,chosen=0;
                    for(int k=0;k<5;k++){
                        int score=0;
                        for(int x=0;x<n;x++){
                            scratch[x]=(byte)(row[x]-predict(k,x>=stride?row[x-stride]&255:0,priorOutput[x]&255,x>=stride?priorOutput[x-stride]&255:0));
                            score+=Math.abs((int)scratch[x]);
                        }
                        if(score<min){min=score;chosen=k;byte[] temp=best;best=scratch;scratch=temp;}
                    }
                    out.write(chosen);out.write(best);
                    byte[] temp=priorOutput;priorOutput=row;row=temp;
                }
                if(in.read()!=-1)throw new IOException("PNG length");
            }finally{deflater.end();}
            emit(f,chunks,coded.length()<raw.length()?coded:raw,target,null,job);
            if(palette!=null&&target.length()>input.length()/4){
                trial=Files.temp(dir);
                for(Box[] level:palette.levels()){
                    byte[] colors=palette.encode(level,coded,job);
                    emit(f,chunks,coded,trial,colors,job);
                    if(trial.length()<target.length()){
                        try(RandomAccessFile source=new RandomAccessFile(trial,"r");OutputStream sink=new FileOutputStream(target)){
                            transfer(source,source.length(),sink,null,job);
                        }
                    }
                    if(target.length()<=input.length()/4)break;
                }
            }
        }finally{raw.delete();if(coded!=null)coded.delete();if(trial!=null)trial.delete();}
    }
    static final class Box {
        List<Integer> keys;
        int axis,cut;
        double score;
        byte[] rgb=new byte[3];
    }
    static final class Palette {
        final int width,height;
        final short[] pixels;
        final int[] count=new int[32768];
        final long[][] sums=new long[3][32768];
        int used;
        Palette(int w,int h){width=w;height=h;pixels=new short[w*h];}
        boolean add(byte[] row,int stride){
            for(int i=0;i<row.length;i+=stride){
                if(stride==4&&row[i+3]!=-1)return false;
                int key=((row[i]&248)<<7)|((row[i+1]&248)<<2)|((row[i+2]&255)>>3);
                pixels[used++]=(short)key;count[key]++;
                for(int c=0;c<3;c++)sums[c][key]+=row[i+c]&255;
            }
            return true;
        }
        Box measure(List<Integer> keys){
            Box box=new Box();box.keys=keys;
            for(int c=0;c<3;c++){
                long weight=0,sum=0,squares=0,actual=0;
                for(int key:keys){
                    long value=(key>>(10-5*c))&31;
                    weight+=count[key];sum+=value*count[key];squares+=value*value*count[key];actual+=sums[c][key];
                }
                box.rgb[c]=(byte)((actual+weight/2)/weight);
                double variance=(squares-sum*(double)sum/weight)*(c==1?1.5:c==0?1.0:.75);
                if(variance>box.score){box.score=variance;box.axis=10-5*c;box.cut=(int)(sum/weight);}
            }
            return box;
        }
        List<Box[]> levels(){
            List<Integer> keys=new ArrayList<>();
            for(int i=0;i<count.length;i++)if(count[i]>0)keys.add(i);
            List<Box> boxes=new ArrayList<>();boxes.add(measure(keys));
            List<Box[]> levels=new ArrayList<>();
            while(true){
                if(boxes.size()>=16&&(boxes.size()&(boxes.size()-1))==0)levels.add(boxes.toArray(new Box[0]));
                if(boxes.size()==256)break;
                Box box=boxes.get(0);
                for(Box item:boxes)if(item.score>box.score)box=item;
                if(box.score<=0){
                    if(levels.isEmpty()||levels.get(levels.size()-1).length!=boxes.size())levels.add(boxes.toArray(new Box[0]));
                    break;
                }
                List<Integer> left=new ArrayList<>(),right=new ArrayList<>();
                for(int key:box.keys)(((key>>box.axis)&31)<=box.cut?left:right).add(key);
                boxes.remove(box);boxes.add(measure(left));boxes.add(measure(right));
            }
            Collections.reverse(levels);return levels;
        }
        byte[] encode(Box[] boxes,File data,Files.Job job)throws IOException{
            boolean packed=boxes.length<=16;
            byte[] map=new byte[32768],palette=new byte[boxes.length*3],row=new byte[(packed?(width+1)/2:width)+1];
            for(int i=0;i<boxes.length;i++){
                for(int k:boxes[i].keys)map[k]=(byte)i;
                System.arraycopy(boxes[i].rgb,0,palette,i*3,3);
            }
            try(DeflaterOutputStream out=new DeflaterOutputStream(new BufferedOutputStream(new FileOutputStream(data)))){
                for(int y=0;y<height;y++){
                    job.check();
                    if(packed){
                        for(int x=0;x<width;x+=2)
                            row[x/2+1]=(byte)((map[pixels[y*width+x]]<<4)|(x+1<width?map[pixels[y*width+x+1]]:0));
                    }else for(int x=0;x<width;x++)row[x+1]=map[pixels[y*width+x]];
                    out.write(row);
                }
            }
            return palette;
        }
    }
}
