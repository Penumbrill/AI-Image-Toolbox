using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace QQImageSwitch
{
    sealed class CompressionPage : ToolPage
    {
        readonly SoftList queue=new SoftList{Dock=DockStyle.Top,Height=184,IntegralHeight=false,
            SelectionMode=SelectionMode.MultiExtended,HorizontalScrollbar=true,BorderStyle=BorderStyle.None};
        readonly List<string> files=new List<string>();
        readonly SoftCombo mode=new SoftCombo{Width=300};
        readonly Label report=Ui.RawText("");
        internal CompressionPage(ExportLocation location,Action<bool> changed)
            :base("图像体积缩小","批量压缩静态 PNG 和 JPG，保留宽高、像素数与原格式。",location,changed)
        {
            Ui.Add(Body,Ui.Flow(Ui.Button("导入 PNG / JPG",delegate{Pick();},true),
                Ui.Button("移除选中",delegate{foreach(int i in queue.SelectedIndices.Cast<int>().OrderByDescending(x=>x))files.RemoveAt(i);RefreshQueue();}),
                Ui.Button("清空队列",delegate{files.Clear();RefreshQueue();})));
            var card=Ui.Column(new Padding(16));card.BackColor=Color.White;card.SuspendLayout();
            mode.Items.AddRange(new object[]{"无损优先","均衡（有损）","目标节省 75%（有损）"});mode.SelectedIndex=0;
            Ui.Add(card,Ui.Flow(Ui.Text("压缩模式",11,true),mode));
            Ui.Add(card,Ui.Text("无损档保留像素值。目标档可能减少颜色或降低 JPG 画质，实际节省比例因图片而异。",9));
            Ui.Add(card,Ui.Text("仅保存变小的副本。压缩会精简元数据，请保留原图。",9));
            Ui.Add(card,Ui.Text("原图与压缩结果",11,true));Ui.Add(card,queue);Ui.Add(card,report);
            card.ResumeLayout(false);Ui.Add(Body,card);
            ActionButton("压缩全部",async delegate{await Export(true);});
            ActionButton("压缩选中",async delegate{await Export(false);},false);
            AllowDrop=true;
            DragEnter+=delegate(object s,DragEventArgs e){if(!Busy&&e.Data.GetDataPresent(DataFormats.FileDrop))e.Effect=DragDropEffects.Copy;};
            DragDrop+=delegate(object s,DragEventArgs e){if(!Busy)Import((string[])e.Data.GetData(DataFormats.FileDrop));};
            FinishLayout();
        }
        void Pick()
        {
            using(var d=new OpenFileDialog{Multiselect=true,Filter="PNG / JPG|*.png;*.jpg;*.jpeg"})
                if(L.Show(d,FindForm())==DialogResult.OK)Import(d.FileNames);
        }
        void Import(string[] paths)
        {
            var seen=new HashSet<string>(files,StringComparer.OrdinalIgnoreCase);
            foreach(string path in paths)if(seen.Add(path))files.Add(path);
            RefreshQueue();
        }
        void RefreshQueue()
        {
            queue.BeginUpdate();
            try
            {
                report.Text="";queue.Items.Clear();
                foreach(string path in files)queue.Items.Add(Path.GetFileName(path));
                if(files.Count>0)queue.SelectedIndex=0;
            }
            finally{queue.EndUpdate();}
        }
        static string Sizes(long before,long after)
        {
            return string.Format("{0:N1} KiB → {1:N1} KiB   (−{2:0.0}%)",before/1024.0,after/1024.0,100.0*(before-after)/before);
        }
        async Task Export(bool all)
        {
            var indices=all?Enumerable.Range(0,files.Count).ToArray():queue.SelectedIndices.Cast<int>().ToArray();
            if(indices.Length==0){Status.Text=files.Count==0?"请先导入图片。":"请先选中要处理的图片。";return;}
            if(!OutputFolder.Ready())return;
            string folder=OutputFolder.Destination;int preset=mode.SelectedIndex;
            await Run(async token=>{
                long total=0,output=0;int count=0;
                var lines=new List<string>();
                foreach(int index in indices)
                {
                    token.ThrowIfCancellationRequested();
                    string file=files[index],line=Path.GetFileName(file)+"   ";
                    Status.Text=(lines.Count+1)+" / "+indices.Length+"   "+Path.GetFileName(file);
                    try
                    {
                        string result=await Task.Run(()=>ImageCompression.Compress(file,folder,preset,token),token);
                        if(result==null)line+=L.T("未变小，已跳过");
                        else
                        {
                            long before=new FileInfo(file).Length,after=new FileInfo(result).Length;
                            total+=before;output+=after;count++;line+=Sizes(before,after);
                        }
                    }
                    catch(OperationCanceledException){throw;}
                    catch(Exception e){line+=e.Message;}
                    queue.Items[index]=line;lines.Add(line);
                }
                report.Text=(L.English?"Saved ":"已保存 ")+count+" / "+indices.Length+(count>0?"    "+Sizes(total,output):"");
                return report.Text+"\n"+string.Join("\n",lines);
            });
        }
    }
}
