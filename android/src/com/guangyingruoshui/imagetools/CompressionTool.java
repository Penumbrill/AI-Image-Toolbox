package com.guangyingruoshui.imagetools;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.widget.LinearLayout;
import android.widget.TextView;
import java.io.*;
import java.util.*;

final class CompressionTool {
    static void build(MainActivity a,LinearLayout body){
        MainActivity.State state=a.state[11];
        LinearLayout c=a.card(body,a.t("静态 PNG / JPG","Static PNG / JPG"));
        c.addView(a.label(a.t("保留宽高、像素数和原格式。只保存变小的副本，压缩会精简元数据，请保留原图。",
            "Keeps dimensions, pixel count and format. Only smaller copies are saved. Metadata may be removed. Keep your originals."),13,false));
        Widgets.Preview p=a.preview(c,a.t("原图预览","Original preview"));
        TextView report=a.label("",13,false);
        Runnable update=()->{a.previewFile(p,a.current(state)==null?null:a.current(state).file);report.setText("");};
        a.bindEmptyPreview(p,()->a.importImages(state,update));
        a.buttons(c,a.button(a.t("导入 PNG / JPG","Import PNG / JPG"),()->a.importImages(state,update)));
        a.queue(c,state,update);
        a.spinner(c,a.t("压缩模式","Compression mode"),new String[]{
            a.t("无损优先","Lossless"),a.t("均衡（有损）","Balanced (lossy)"),a.t("目标节省 75%（有损）","Target 75% savings (lossy)")},
            a.compressionMode,i->a.compressionMode=i);
        c.addView(a.label(a.t("无损档保留像素值。目标档可能减少颜色或降低 JPG 画质，实际节省比例因图片而异。",
            "Lossless preserves pixel values. Target mode can reduce colors or JPEG quality. Savings vary by image."),12,false));
        c.addView(report);
        a.buttons(c,a.button(a.t("压缩全部","Compress all"),()->run(a,report,true)),
            a.button(a.t("压缩选中","Compress selected"),()->run(a,report,false)));
    }
    static String sizes(MainActivity a,long before,long after){
        return a.size(before)+" → "+a.size(after)+String.format(Locale.ROOT," (−%.1f%%)",100.0*(before-after)/before);
    }
    static void run(MainActivity a,TextView report,boolean all){
        List<MainActivity.Entry> entries=a.snapshot(a.state[11],all);
        if(entries.isEmpty()){a.toast(a.t("请先导入图片","Import images first"));return;}
        int mode=a.compressionMode;
        String feature=MainActivity.FOLDERS[11];
        a.lastFeature=feature;report.setText("");
        StringBuilder lines=new StringBuilder();
        a.task(job->{
            List<File> outputs=new ArrayList<>();long before=0,after=0;
            int i=0;
            for(MainActivity.Entry entry:entries){
                if(job.cancelled)break;
                File f=entry.file;
                lines.append('\n').append(f.getName()).append("  ");
                try{
                    File result=compress(f,a.outputDir,mode,job);
                    if(result==null)lines.append(a.t("未变小，已跳过","No reduction, skipped"));
                    else{
                        outputs.add(result);before+=f.length();after+=result.length();
                        lines.append(sizes(a,f.length(),result.length()));
                    }
                }catch(InterruptedIOException cancelled){break;}
                catch(Exception error){lines.append(a.error(error));}
                if(job.progress!=null)job.progress.update(++i,entries.size());
            }
            lines.insert(0,a.t("已压缩 ","Compressed ")+outputs.size()+" / "+entries.size()+(before>0?"   "+sizes(a,before,after):""));
            return outputs;
        },files->{report.setText(lines.toString());a.saveOutputs(files,feature);});
    }
    static BitmapFactory.Options bounds(File file)throws IOException{
        BitmapFactory.Options opts=new BitmapFactory.Options();opts.inJustDecodeBounds=true;
        BitmapFactory.decodeFile(file.getPath(),opts);
        if(opts.outWidth<=0||opts.outHeight<=0)throw new IOException("无法读取图片 / Cannot read image");
        return opts;
    }
    static File compress(File input,File dir,int mode,Files.Job job)throws Exception{
        job.check();
        BitmapFactory.Options original=bounds(input);
        String ext=Files.ext(input.getName());
        boolean png=ext.equals(".png")&&"image/png".equals(original.outMimeType);
        if(!png&&!((ext.equals(".jpg")||ext.equals(".jpeg"))&&"image/jpeg".equals(original.outMimeType)))
            throw new IOException("请选择格式与扩展名相符的 PNG 或 JPG / Expected matching PNG or JPEG");
        File tmp=png?Files.temp(dir):Metadata.clean(input,dir,job);
        try{
            if(png)PngCompressor.compress(input,tmp,mode,job);
            else if(mode!=0&&tmp.length()>input.length()/4){
                long bytes=4L*original.outWidth*original.outHeight;
                if(bytes>Math.min(128L*1024*1024,Runtime.getRuntime().maxMemory()/2))
                    throw new IOException("图片超过内存预算 / Image exceeds memory budget");
                int orientation=Metadata.imageOrientation(input);
                Bitmap bitmap=BitmapFactory.decodeFile(input.getPath());
                if(bitmap==null)throw new IOException("JPEG");
                try{
                    for(int quality:mode==1?new int[]{88}:new int[]{88,78,65,50,35,22}){
                        job.check();
                        File candidate=Files.temp(dir);
                        try{
                            try(OutputStream out=new BufferedOutputStream(new FileOutputStream(candidate))){
                                if(!bitmap.compress(Bitmap.CompressFormat.JPEG,quality,out))throw new IOException("JPEG");
                            }
                            if(orientation>1)tagOrientation(candidate,orientation,job);
                            if(candidate.length()<tmp.length()){
                                tmp.delete();tmp=candidate;candidate=null;
                            }
                        }finally{if(candidate!=null)candidate.delete();}
                        if(tmp.length()<=input.length()/4)break;
                    }
                }finally{bitmap.recycle();}
            }
            job.check();
            if(tmp.length()>=input.length())return null;
            BitmapFactory.Options result=bounds(tmp);
            if(original.outWidth!=result.outWidth||original.outHeight!=result.outHeight||
                !original.outMimeType.equals(result.outMimeType)||Metadata.imageOrientation(input)!=Metadata.imageOrientation(tmp))
                throw new IOException("尺寸、格式或方向校验失败 / Dimension, format or orientation mismatch");
            String name=input.getName();
            File out=Files.unique(dir,Files.stem(name)+"_compressed"+name.substring(name.lastIndexOf('.')));
            Files.commit(tmp,out,job);return out;
        }finally{tmp.delete();}
    }
    // Insert a minimal orientation tag without rotating the stored JPEG pixels.
    static void tagOrientation(File image,int orientation,Files.Job job)throws IOException{
        byte[] tag=Files.concat(new byte[]{-1,-31,0,34,69,120,105,102,0,0},Metadata.orientationExif(orientation));
        try(RandomAccessFile f=new RandomAccessFile(image,"rw")){
            byte[] block=new byte[65536];
            for(long end=f.length();end>2;){
                job.check();int n=(int)Math.min(block.length,end-2);end-=n;
                f.seek(end);f.readFully(block,0,n);f.seek(end+tag.length);f.write(block,0,n);
            }
            f.seek(2);f.write(tag);
        }
    }
}
