using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed class PhaseShift : Form {
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint mode);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc,int x,int y,IntPtr icon,int w,int h,int step,IntPtr brush,int flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc,int w,int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dest,int x,int y,int w,int h,IntPtr src,int sx,int sy,int op);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dest,int x,int y,int w,int h,IntPtr src,int sx,int sy,int sw,int sh,int op);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc,int x,int y);
    const int Copy=0xCC0020, Invert=0x330008, Seconds=60;
    sealed class Surface : IDisposable {
        public IntPtr dc;
        IntPtr bitmap, old;
        public Surface(IntPtr screen,int w,int h) {
            dc=CreateCompatibleDC(screen);
            bitmap=CreateCompatibleBitmap(screen,w,h);
            old=SelectObject(dc,bitmap);
            if(old==IntPtr.Zero) { Dispose(); throw new InvalidOperationException("GDI buffer allocation failed"); }
        }
        public void Dispose() {
            if(dc==IntPtr.Zero) return;
            SelectObject(dc,old);
            DeleteObject(bitmap);
            DeleteDC(dc);
            dc=IntPtr.Zero;
        }
    }
    readonly Stopwatch clock=new Stopwatch();
    readonly Timer timer=new Timer { Interval=15 };
    readonly Icon[] icons={SystemIcons.Error,SystemIcons.Warning,SystemIcons.Error,SystemIcons.Information,SystemIcons.Question};
    readonly Point[] trail=new Point[32], marks=new Point[96];
    readonly Random random=new Random();
    readonly Random colors=new Random();
    [DllImport("gdi32.dll")] static extern bool PlgBlt(IntPtr dest,[In] Point[] corners,IntPtr src,int x,int y,int width,int height,IntPtr maskBitmap,int mx,int my);
    [DllImport("msimg32.dll")] static extern bool AlphaBlend(IntPtr dest,int x,int y,int width,int height,IntPtr src,int sx,int sy,int sw,int sh,int blend);
    readonly Point[] corners=new Point[3];
    Surface scene,small,turn,history;
    int rw,rh;
    double lastTurn=-1;
    double nextError=40, nextTunnel, lostFocus=-1;
    int colorSlot=-1, mask;
    [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(int color);
    sealed class Notice : Form {
        public Surface snapshot;
        public bool testing;
        protected override void Dispose(bool disposing) {
            if(disposing && snapshot!=null) { snapshot.Dispose(); snapshot=null; }
            base.Dispose(disposing);
        }
        protected override bool ShowWithoutActivation { get { return true; } }
    }
    readonly int w,h;
    Surface desktop,frame,previous,incoming;
    readonly object sync=new object();
    readonly System.Threading.ManualResetEvent stop=new System.Threading.ManualResetEvent(false);
    System.Threading.Thread reader;
    bool pending;
    Exception readError;
    int originX,originY;
    MemoryStream wave;
    SoundPlayer player;
    Exception failure;
    double nextCapture, nextMark;
    int marked, lastStage=-1, issued;
    bool closing;

    PhaseShift(Rectangle area,bool sound) {
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.None;
        Bounds=area;
        TopMost=true;
        SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint,true);
        originX=area.Left; originY=area.Top; w=area.Width; h=area.Height;
        IntPtr screen=GetDC(IntPtr.Zero);
        try {
            incoming=new Surface(screen,w,h);
            desktop=new Surface(screen,w,h);
            frame=new Surface(screen,w,h);
            previous=new Surface(screen,w,h);
            scene=new Surface(screen,w,h);
            rw=Math.Min(w,1024); rh=h*rw/w;
            small=new Surface(screen,rw,rh);
            turn=new Surface(screen,rw,rh);
            history=new Surface(screen,rw,rh);
            if(sound) wave=Synth();
        } catch { Dispose(); throw; }
        finally { ReleaseDC(IntPtr.Zero,screen); }
        timer.Tick+=delegate { TickFrame(); };
        KeyDown+=delegate(object o,KeyEventArgs e) { if(e.KeyCode==Keys.Escape) Close(); };
        MouseDown+=delegate { Close(); };
    }
    protected override void OnFormClosing(FormClosingEventArgs e) {
        closing=true;
        timer.Stop(); clock.Stop();
        base.OnFormClosing(e);
    }
    protected override void Dispose(bool disposing) {
        if(disposing && !IsDisposed) {
            stop.Set();
            if(reader!=null && reader.IsAlive) reader.Join();
            stop.Dispose();
            timer.Dispose();
            if(scene!=null) scene.Dispose();
            if(small!=null) small.Dispose();
            if(turn!=null) turn.Dispose();
            if(history!=null) history.Dispose();
            if(incoming!=null) incoming.Dispose();
            if(player!=null) { player.Stop(); player.Dispose(); }
            if(wave!=null) wave.Dispose();
            if(frame!=null) frame.Dispose();
            if(previous!=null) previous.Dispose();
            if(desktop!=null) desktop.Dispose();
        }
        base.Dispose(disposing);
    }
    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        try {
            if(!SetWindowDisplayAffinity(Handle,0x11)) throw new Exception("Не удалось исключить окно из захвата.");
            Activate();
            if(wave!=null) { player=new SoundPlayer(wave); player.Load(); player.PlayLooping(); }
            reader=new System.Threading.Thread(ReadLoop) { IsBackground=true };
            reader.Start();
            clock.Start(); timer.Start();
        } catch(Exception ex) { failure=ex; Close(); }
    }
    void ReadLoop() {
        try {
            do {
                ReadDesktop(incoming);
                lock(sync) pending=true;
                while(!stop.WaitOne(30)) {
                    lock(sync) if(!pending) break;
                }
            } while(!stop.WaitOne(0));
        } catch(Exception ex) { lock(sync) readError=ex; }
    }
    void ReadDesktop(Surface target) {
        IntPtr screen=GetDC(IntPtr.Zero);
        try {
            if(!BitBlt(target.dc,0,0,w,h,screen,originX,originY,Copy)) throw new Exception("Захват экрана недоступен.");
            GdiFlush();
        } finally { ReleaseDC(IntPtr.Zero,screen); }
    }
    int cycle;
    double CycleTime(double elapsed) {
        int number=(int)(elapsed/Seconds);
        if(number!=cycle) {
            cycle=number;
            issued=marked=0;
            lastStage=-1;
            nextError=40;
            nextTunnel=0;
            if(Visible && ActiveForm!=null) Activate();
            foreach(Form box in OwnedForms) box.Close();
            lastTurn=-1;
        }
        return elapsed%Seconds;
    }
    void TickFrame() {
        double t=clock.Elapsed.TotalSeconds;
        if(closing) return;
        if((GetAsyncKeyState(27)&0x8000)!=0) { Close(); return; }
        try {
            // Focus may be temporarily unset while owned windows close.
            if(ActiveForm!=null) lostFocus=-1;
            else if(lostFocus<0) lostFocus=t;
            else if(t-lostFocus>1.2) { Close(); return; }
            if(t>=nextCapture) {
                if(Screen.PrimaryScreen.Bounds!=Bounds) { Close(); return; }
                nextCapture=t+.5;
            }
            lock(sync) {
                if(readError!=null) throw readError;
                if(pending) {
                    GdiFlush();
                    Surface tmp=desktop; desktop=incoming; incoming=tmp;
                    pending=false;
                }
            }
            t=CycleTime(t);
            UpdateErrors(t,false);
            Render(t,PointToClient(Cursor.Position));
            Invalidate();
        } catch(Exception ex) { failure=ex; Close(); }
    }
    void UpdateErrors(double t,bool test) {
        if(t<nextError) return;
        nextError=t+.74;
        Notice box=(Notice)ErrorWindow(issued++);
        box.testing=test;
        if(test) { box.TopMost=false; box.Location=new Point(-30000,-30000); box.Opacity=0; }
        else box.Opacity=.32;
        box.Show(this);
        using(Bitmap image=new Bitmap(box.Width,box.Height)) {
            box.DrawToBitmap(image,new Rectangle(Point.Empty,box.Size));
            box.snapshot=new Surface(frame.dc,box.Width,box.Height);
            using(Graphics g=Graphics.FromHdc(box.snapshot.dc)) g.DrawImageUnscaled(image,0,0);
        }
    }
    void Palette(double t) {
        int slot=t<25.75?-1:(int)((t-25.75)/3);
        if(slot!=colorSlot) {
            colorSlot=slot;
            mask=slot<0?0:colors.Next(0x101010,0xF0F0F0);
        }
    }
    void Present(IntPtr dc,double t) {
        // XOR the source with a solid RGB brush in one pass, outside the feedback loop.
        int tint=mask;
        if(t>=22 && ((int)((t-22)/1.5)%2)==0) tint^=0xFFFFFF;
        if(tint==0 || tint==0xFFFFFF) {
            BitBlt(dc,0,0,w,h,frame.dc,0,0,tint==0?Copy:Invert);
            return;
        }
        IntPtr brush=CreateSolidBrush(tint);
        IntPtr old=SelectObject(dc,brush);
        try { BitBlt(dc,0,0,w,h,frame.dc,0,0,0x003C004A); }
        finally { SelectObject(dc,old); DeleteObject(brush); }
    }
    protected override void OnPaint(PaintEventArgs e) {
        if(closing || frame==null) return;
        IntPtr dc=e.Graphics.GetHdc();
        try { Present(dc,clock.Elapsed.TotalSeconds%Seconds); }
        finally { e.Graphics.ReleaseHdc(dc); }
    }
    void Stamp(int index,Point p) {
        Icon icon=icons[index%icons.Length];
        DrawIconEx(scene.dc,p.X-icon.Width/2,p.Y-icon.Height/2,icon.Handle,0,0,0,IntPtr.Zero,3);
    }
    void PaintBase(double t) {
        PaintBands(t,frame.dc,scene.dc,w,h);
    }
    void PaintBands(double t,IntPtr d,IntPtr src,int w,int h) {
        if(t<20) {
            BitBlt(d,0,0,w,h,src,0,0,Copy);
            return;
        }
        int side=t<30?3:(int)((t-30)/2.5)%4;
        bool mx=side<2,my=side==1||side==2;
        int edge=(int)(w*Math.Min(1,(t-20)/1.6)*(.78+.22*Math.Cos((t-25)*1.25)));
        // Combine mirror, scanline offsets and inversion in one pass over the source.
        for(int y=0;y<h;y+=32) {
            int rows=Math.Min(32,h-y);
            int shift=(int)(w*.032*Math.Sin(y*.018+t*5)*Math.Sin(t*1.7));
            for(int x=0;x<w;) {
                int start=(x-shift+w)%w;
                int length=Math.Min((x<edge?edge:w)-x,w-start);
                int op=x<edge?Invert:Copy;
                if(!mx && !my) BitBlt(d,x,y,length,rows,src,start,y,op);
                else StretchBlt(d,x,y,length,rows,src,mx?w-1-start:start,my?h-1-y:y,
                    mx?-length:length,my?-rows:rows,op);
                x+=length;
            }
        }
    }
    void Fracture(double t,IntPtr d,int w,int h) {
        // Falling columns and horizontal displacements.
        for(int i=0;i<21;i++) {
            int x=(i*173+w/13)%w;
            if(t>=50 && x>w/6 && x<w*5/6) continue;
            int drop=(int)((t*210+i*137)%(h/2));
            BitBlt(d,x,drop,12+i%5*7,h/2,d,x,0,Copy);
        }
        for(int i=0;i<10;i++) {
            int y=random.Next(h),x=random.Next(w);
            if(t>=50 && y>h/6 && y<h*5/6) continue;
            BitBlt(d,x+random.Next(-80,81),y,w/4,random.Next(3,42),d,x,y,i==0?Invert:Copy);
        }
        if(t>=40) {
            // Magnified square fragments, advancing with the music.
            int size=Math.Min(w,h)/9;
            for(int i=0;i<7;i++) {
                int x=((int)(t*4)*157+i*347)%(w-size);
                int y=((int)(t*4)*83+i*223)%(h-size);
                if(t>=50 && x>w/6 && x<w*5/6) continue;
                StretchBlt(d,x,y,size,size,d,x,y,size/5,size/5,Copy);
            }
        }
    }
    void Tunnel(IntPtr d,IntPtr source,int w,int h) {
        // Equal opposite margins keep the vanishing point fixed even on ultrawide displays.
        int x=Math.Max(2,w/35),y=Math.Max(2,h/35);
        StretchBlt(d,x,y,w-2*x,h-2*y,source,0,0,w,h,Copy);
        // Invert only the rim so the recursive copies don't flash the entire screen.
        BitBlt(d,0,0,w,y/2,d,0,0,Invert);
        BitBlt(d,0,h-y/2,w,y/2,d,0,h-y/2,Invert);
        BitBlt(d,0,y/2,x/2,h-2*(y/2),d,0,y/2,Invert);
        BitBlt(d,w-x/2,y/2,x/2,h-2*(y/2),d,w-x/2,y/2,Invert);
    }
    void PlaceNotices(Point cursor) {
        foreach(Form f in OwnedForms) {
            Notice box=f as Notice;
            if(box==null || box.snapshot==null) continue;
            int x=box.Left-originX,y=box.Top-originY;
            if(!box.testing) {
                bool hover=new Rectangle(x,y,box.Width,box.Height).Contains(cursor);
                double opacity=hover || box.ContainsFocus?1:.32;
                if(Math.Abs(box.Opacity-opacity)>.01) box.Opacity=opacity;
            }
            BitBlt(scene.dc,x,y,box.Width,box.Height,box.snapshot.dc,0,0,Copy);
        }
    }
    void RotateBlur(double t) {
        // Keep a lower-resolution motion history, independent of tunnel feedback.
        double u=t-34, strength=Math.Min(1,u/1.5);
        double angle=strength*(.19*Math.Sin(u*1.47)+.09*Math.Sin(u*2.7));
        double cx=rw*(.5+.12*strength*Math.Sin(u*1.24));
        double cy=rh*(.5+.16*strength*Math.Sin(u*1.93));
        double c=Math.Cos(angle),s=Math.Sin(angle);
        for(int i=0;i<3;i++) {
            double x=(i==1?.5:-.5)*rw, y=(i==2?.5:-.5)*rh;
            corners[i]=new Point((int)Math.Round(cx+x*c-y*s),(int)Math.Round(cy+x*s+y*c));
        }
        StretchBlt(turn.dc,0,0,rw,rh,scene.dc,0,0,w,h,Copy);
        PaintBands(t,small.dc,turn.dc,rw,rh);
        Fracture(t,small.dc,rw,rh);
        bool reset=lastTurn<0 || t-lastTurn>.4 || t<lastTurn;
        if(reset) BitBlt(history.dc,0,0,rw,rh,small.dc,0,0,Copy);
        // Fill exposed corners with the same scene before blending successive poses.
        BitBlt(turn.dc,0,0,rw,rh,small.dc,0,0,Copy);
        if(!PlgBlt(turn.dc,corners,small.dc,0,0,rw,rh,IntPtr.Zero,0,0))
            throw new InvalidOperationException("Rotation failed");
        int alpha=(int)(255*(1-Math.Exp(-Math.Max(.012,t-lastTurn)/.095)));
        if(!AlphaBlend(history.dc,0,0,rw,rh,turn.dc,0,0,rw,rh,alpha<<16))
            throw new InvalidOperationException("Motion blend failed");
        if(t<50) StretchBlt(frame.dc,0,0,w,h,history.dc,0,0,rw,rh,Copy);
        lastTurn=t;
    }
    void Render(double t,Point cursor) {
        int stage=(int)t/10;
        if(lastStage<0 || stage<lastStage) {
            marked=0; nextMark=t;
            for(int i=0;i<trail.Length;i++) trail[i]=cursor;
        }
        lastStage=stage;
        Surface swap=previous; previous=frame; frame=swap;
        Palette(t);
        bool advance=stage!=5 || t>=nextTunnel;
        if(!advance) {
            BitBlt(frame.dc,0,0,w,h,previous.dc,0,0,Copy);
            return;
        }
        BitBlt(scene.dc,0,0,w,h,desktop.dc,0,0,Copy);
        if(t>=nextMark) {
            marks[marked++%marks.Length]=new Point(random.Next(w),random.Next(h));
            nextMark=t+(stage==0?.115:.045);
        }
        for(int i=0;i<Math.Min(marked,marks.Length);i++) Stamp(i,marks[i]);
        if(stage>=3) {
            for(int i=0;i<14;i++) {
                double angle=t*2.2+i*Math.PI/7;
                double radius=90+32*Math.Sin(t*4+i*.9);
                Stamp(i,new Point(cursor.X+(int)(radius*Math.Cos(angle)),
                                  cursor.Y+(int)(radius*Math.Sin(angle))));
            }
        }
        Array.Copy(trail,0,trail,1,trail.Length-1);
        trail[0]=cursor;
        Point last=cursor;
        for(int i=trail.Length-1;i>=0;i--) {
            Point p=trail[i];
            if(i==trail.Length-1||Math.Abs(p.X-last.X)+Math.Abs(p.Y-last.Y)>17) {
                Stamp(stage==0?0:i/3,p);
                last=p;
            }
        }
        if(stage>=4) PlaceNotices(cursor);
        if(t>=34) RotateBlur(t);
        else PaintBase(t);
        if(stage>=1 && t<34) Fracture(t,frame.dc,w,h);
        if(stage==5) {
            nextTunnel=t+.15;
            StretchBlt(small.dc,0,0,rw,rh,previous.dc,0,0,w,h,Copy);
            BitBlt(turn.dc,0,0,rw,rh,history.dc,0,0,Copy);
            Tunnel(turn.dc,small.dc,rw,rh);
            // Feed live motion into the tunnel without moving its centre.
            AlphaBlend(turn.dc,0,0,rw,rh,history.dc,0,0,rw,rh,29<<16);
            StretchBlt(frame.dc,0,0,w,h,turn.dc,0,0,rw,rh,Copy);
        }
    }
    Form ErrorWindow(int i) {
        string[] errors={
            "The memory could not be read.",
            "Недопустимый дескриптор окна.",
            "A fatal exception 0E has occurred.",
            "Stack overflow at address 0xDEADC0DE.",
            "Не удалось инициализировать экран."
        };
        Form box=new Notice {
            Text="PhaseShift.exe — Ошибка приложения",
            Font=SystemFonts.MessageBoxFont, FormBorderStyle=FormBorderStyle.FixedDialog,
            StartPosition=FormStartPosition.Manual,ShowInTaskbar=false,TopMost=true,
            MinimizeBox=false,MaximizeBox=false,ShowIcon=false,KeyPreview=true,
            ClientSize=new Size(385,148), BackColor=Color.White
        };
        box.Location=new Point(Left+random.Next(Math.Max(1,w-box.Width+1)),
            Top+random.Next(Math.Max(1,h-box.Height+1)));
        Panel footer=new Panel { Dock=DockStyle.Bottom,Height=48,BackColor=SystemColors.Control };
        Button ok=new Button { Text="ОК",Bounds=new Rectangle(293,11,80,26),UseVisualStyleBackColor=true };
        ok.Click+=delegate { box.Close(); };
        footer.Controls.Add(ok);
        box.AcceptButton=ok;
        box.KeyDown+=delegate(object sender,KeyEventArgs e) {
            if(e.KeyCode==Keys.Escape) { e.SuppressKeyPress=true; Close(); }
        };
        box.Controls.Add(footer);
        box.Controls.Add(new Label { Text=errors[i%errors.Length]+"\n\nКод ошибки: 0x"+(0xC0000005u+(uint)i).ToString("X8"),
            Bounds=new Rectangle(65,21,312,76) });
        box.Paint+=delegate(object sender,PaintEventArgs e) {
            e.Graphics.DrawIcon(i%4==3?SystemIcons.Warning:SystemIcons.Error,19,23);
        };
        return box;
    }
    static DialogResult Prompt() {
        using(Form f=new Form {
            Text="PhaseShift.exe  —  WARNING",StartPosition=FormStartPosition.CenterScreen,
            FormBorderStyle=FormBorderStyle.FixedDialog,MinimizeBox=false,MaximizeBox=false,
            Icon=SystemIcons.Warning,BackColor=Color.White,Font=SystemFonts.MessageBoxFont,
            ClientSize=new Size(512,279)
        }) {
            f.Paint+=delegate(object sender, PaintEventArgs e) { e.Graphics.DrawIcon(SystemIcons.Error,22,24); };
            f.Controls.Add(new Label { Text="WARNING!  This program simulates a virus.",
                ForeColor=Color.DarkRed,Font=new Font("Segoe UI",14,FontStyle.Bold),
                Bounds=new Rectangle(68,22,440,40) });
            f.Controls.Add(new Label { Text="Запустить имитацию вируса PhaseShift.exe?\n\nПоказ повторяется каждую минуту до выхода по Esc. Будут окна ошибок и резкие смены цвета. Файлы и настройки не изменятся.\n\nПри чувствительности к вспышкам отмените запуск.\nЗвук резкий. Сначала снизьте громкость. Выход — Esc.",
                Bounds=new Rectangle(69,67,425,150) });
            Panel bar=new Panel { Dock=DockStyle.Bottom, Height=57, BackColor=SystemColors.Control };
            string[] names={"Запустить со звуком","Без звука","Отмена"};
            DialogResult[] results={DialogResult.Yes,DialogResult.No,DialogResult.Cancel};
            for(int i=0;i<3;i++) {
                Button b=new Button { Text=names[i],DialogResult=results[i],UseVisualStyleBackColor=true,
                    Bounds=new Rectangle(i==0?64:128+i*124,13,i==0?180:116,31) };
                bar.Controls.Add(b);
                if(i==2) { f.CancelButton=b; f.AcceptButton=b; }
            }
            f.Controls.Add(bar);
            f.Shown+=delegate { bar.Controls[2].Focus(); };
            return f.ShowDialog();
        }
    }
    static MemoryStream Synth() {
        const int rate=16000, samples=rate*Seconds;
        MemoryStream s=new MemoryStream(samples*2+44);
        BinaryWriter b=new BinaryWriter(s);
        b.Write(0x46464952); b.Write(samples*2+36); b.Write(0x45564157);
        b.Write(0x20746d66); b.Write(16); b.Write((short)1); b.Write((short)1);
        b.Write(rate); b.Write(rate*2); b.Write((short)2); b.Write((short)16);
        b.Write(0x61746164); b.Write(samples*2);
        // Six original bytebeat patterns at 8 kHz with sine bass and a soft limiter.
        int[] keys={0,0,12,7,3,0,-5,-2,0,7,10,12,15,10,7,3};
        Random noise=new Random(27);
        double phase=0,prev=0,filtered=0;
        for(int n=0;n<samples/2;n++) {
            int stage=n/80000,t=n%80000,k=t/1000;
            int value;
            switch(stage) {
                case 0: value=(t*((t>>10&7)+3)&(t>>4|t>>7)); break;
                case 1: value=((t*5&t>>7)|(t*3&t>>10))^(t>>3); break;
                case 2: value=(t*(6+(t>>12&3))^(t>>3))|(t>>6); break;
                case 3: value=((t>>1)*(7+(t>>9&15)))&(t>>5|85); break;
                case 4: value=(t*(t>>11&7)|t*3)^(t>>4&t>>8); break;
                default: value=((t*9&t>>4)|(t*5&t>>7))^(t*(k%5+1)>>2); break;
            }
            double raw=((value&255)-128)/128.0;
            filtered=.97*filtered+raw-prev; prev=raw;
            phase+=2*Math.PI*82.407*Math.Pow(2,keys[(k*(stage>=4?3:1))%16]/12.0)/8000;
            double u=(t%4000)/8000.0,v=(t%1000)/8000.0;
            double kick=Math.Sin(2*Math.PI*49*u+5*(1-Math.Exp(-65*u)))*Math.Exp(-13*u);
            double bass=Math.Sin(phase+(.4+stage*.3)*Math.Sin(2*phase));
            double hat=(noise.NextDouble()*2-1)*Math.Exp(-55*v);
            double mix=.43*filtered+.28*bass+.48*kick+(k%4==2?.26:.09)*hat;
            double env=Math.Min(1,Math.Min(t,80000-t)/320.0)*Math.Min(1,(samples/2-n)/4800.0);
            short sample=(short)(20500*env*Math.Tanh(mix*1.55));
            b.Write(sample); b.Write(sample);
        }
        b.Flush(); s.Position=0; return s;
    }
    public static void Check() {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        using(var demo=new PhaseShift(Screen.PrimaryScreen.Bounds,false)) {
            if(!SetWindowDisplayAffinity(demo.Handle,0x11)) throw new Exception("Display affinity failed");
            Stopwatch sw=Stopwatch.StartNew();
            for(int j=0;j<6;j++) demo.ReadDesktop(demo.desktop);
            GdiFlush();
            Console.WriteLine("{0}x{1} capture {2:F2} ms",demo.w,demo.h,sw.Elapsed.TotalMilliseconds/6);
            using(Graphics g=Graphics.FromHdc(demo.desktop.dc)) {
                g.Clear(Color.Coral); g.FillRectangle(Brushes.Blue,0,0,demo.w/2,demo.h/2);
            }
            for(int k=0;k<6;k++) {
                sw.Restart();
                for(int i=0;i<40;i++) {
                    demo.Render(10*k+i*.24,new Point(25+i*12,174));
                    GdiFlush();
                }
                Console.WriteLine("Stage {0}: {1:F2} ms",k+1,sw.Elapsed.TotalMilliseconds/40);
            }
            BitBlt(demo.scene.dc,0,0,demo.w,demo.h,demo.desktop.dc,0,0,Copy);
            demo.PaintBase(25);
            if(GetPixel(demo.frame.dc,demo.w/4,100)!=0xffff) throw new Exception("Negative failed");
            demo.PaintBase(34);
            if(GetPixel(demo.frame.dc,3*demo.w/4,3*demo.h/4)!=0xffff) throw new Exception("Flip + inversion failed");
            using(Graphics g=Graphics.FromHdc(demo.previous.dc)) {
                g.Clear(Color.Black);
                g.FillRectangle(Brushes.Blue,demo.w/2-20,demo.h/2-20,40,40);
            }
            demo.Tunnel(demo.frame.dc,demo.previous.dc,demo.w,demo.h);
            if(GetPixel(demo.frame.dc,demo.w/2,demo.h/2)!=0xff0000) throw new Exception("Tunnel center failed");
            using(Form error=demo.ErrorWindow(0)) {
                error.Owner=demo;
                if(error.Handle==IntPtr.Zero || demo.OwnedForms.Length!=1) throw new Exception("Window failed");
                demo.issued=9;
                demo.Render(demo.CycleTime(60.05),Point.Empty);
                if(demo.issued!=0 || demo.marked!=1 || demo.OwnedForms.Length!=0 || demo.lastStage!=0)
                    throw new Exception("Loop reset failed");
                for(int i=1;i<4;i++) {
                    for(int stage=0;stage<6;stage++) {
                        demo.Render(demo.CycleTime(Seconds*i+stage*10+1),Point.Empty);
                        if(demo.lastStage!=stage || demo.marked!=stage+2) throw new Exception("Layer reset failed");
                    }
                    demo.Render(demo.CycleTime(Seconds*(i+1)),Point.Empty);
                }
            }
            using(Graphics g=Graphics.FromHdc(demo.frame.dc)) g.Clear(Color.Black);
            demo.Palette(22);
            demo.Present(demo.previous.dc,22);
            if(GetPixel(demo.previous.dc,1,1)!=0xFFFFFF) throw new Exception("Full inversion failed");
            demo.Palette(27);
            demo.Present(demo.previous.dc,27);
            if(GetPixel(demo.previous.dc,1,1)!=demo.mask) throw new Exception("Color shift failed");
            for(int lap=4;lap<7;lap++) {
                Form first=null;
                for(int j=0;j<27;j++) {
                    double t=demo.CycleTime(Seconds*lap+40+j*.75);
                    demo.UpdateErrors(t,true);
                    Application.DoEvents();
                    if(j==0) first=demo.OwnedForms[0];
                    if(demo.OwnedForms.Length!=j+1 || first.IsDisposed) throw new Exception("Oldest window closed");
                    if(j==26) {
                        Notice sample=(Notice)first;
                        sample.Location=new Point(demo.Left+40,demo.Top+40);
                        demo.Render(46,Point.Empty);
                        if(GetPixel(demo.scene.dc,60,60)!=GetPixel(sample.snapshot.dc,20,20))
                            throw new Exception("Missing error in scene");
                        demo.Render(46.05,Point.Empty);
                        if(demo.lastTurn!=46.05 || demo.corners[0]==Point.Empty) throw new Exception("Motion history failed");
                        sample.Close();
                        if(demo.OwnedForms.Length!=26) throw new Exception("Manual close failed");
                        break;
                    }
                    if(demo.issued!=j+1) throw new Exception("Dialog retention failed");
                }
                demo.CycleTime(Seconds*(lap+1));
                Application.DoEvents();
                if(demo.IsDisposed || demo.closing || demo.OwnedForms.Length!=0) throw new Exception("Loop stopped");
            }
            Console.WriteLine("OK: 81 dialogs, scene composition, rotation, manual close, 3 rollovers, full inversion and random color");
            demo.reader=new System.Threading.Thread(demo.ReadLoop) { IsBackground=true };
            demo.reader.Start();
            sw.Restart();
            while(!demo.pending && sw.ElapsedMilliseconds<3000) System.Threading.Thread.Sleep(10);
            lock(demo.sync) if(!demo.pending) throw new Exception("Capture thread failed");
        }
        using(MemoryStream s=Synth()) {
            if(s.Length!=44+Seconds*32000) throw new Exception("Audio failed");
            using(SoundPlayer sound=new SoundPlayer(s)) sound.Load();
            byte[] data=s.ToArray();
            double sum=0;
            for(int i=44;i<data.Length;i+=2) {
                double x=BitConverter.ToInt16(data,i)/32768.0;
                sum+=x*x;
            }
            Console.WriteLine("Audio RMS: {0:F1} dBFS",10*Math.Log10(2*sum/(data.Length-44)));
        }
        Console.WriteLine("OK: four cycle transitions, fixed tunnel center, render, inversion, flip, owned dialog, background capture, 60 s WAV");
    }
    public static void Run() {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        DialogResult choice=Prompt();
        if(choice!=DialogResult.Yes && choice!=DialogResult.No) return;
        using(PhaseShift demo=new PhaseShift(Screen.PrimaryScreen.Bounds,choice==DialogResult.Yes)) {
            demo.ReadDesktop(demo.desktop);
            demo.Render(0,demo.PointToClient(Cursor.Position));
            Application.Run(demo);
            if(demo.failure!=null) throw demo.failure;
        }
    }
}






