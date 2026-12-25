// 千本桜 — performed by native Windows message boxes and the stock sounds in C:\Windows\Media.
//
// AUDIO  every note is a Windows sound, pitch-shifted and mixed in stereo:
//   melody   Windows Ding (+ Windows Print complete doubling it in the choruses)
//   harmony  Windows Hardware Fail          bass   Windows Critical Stop + Windows Default
//   pad      Windows Notify System Generic (it is already a perfect fifth), side-chained to the kick
//   kick     Critical Stop with a pitch drop  snare  Windows Recycle + Critical Stop
//   hi-hat   Windows Navigation Start         crash  Windows Error + Windows Exclamation
//   risers   Windows Error played backwards    end    tada
// VISUALS  real MessageBox windows. Each lives on its own thread; a pool of them is created invisibly
//   (layered, alpha 0, never activated) while the song renders and recycled for the whole show: a box
//   is placed, retitled, given an icon (any icon, via STM_SETICON) and revealed exactly on its note.
//   Where the music is sparse (the intro, the quiet breakdown) boxes are REALLY created on their notes
//   instead, so the system's own open/close animations play.
//   Boxes apply moves/alpha/icons themselves, on their own thread, when the show posts them a work
//   message; the animation thread only decides what should happen. See Show.cs.in.
// Esc stops the show at any time.
//
// Built with the C# compiler that ships with Windows (.NET Framework 4); see build.py.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;

static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MSGBOXPARAMS
    {
        public uint cbSize; public IntPtr hwndOwner; public IntPtr hInstance;
        public string lpszText; public string lpszCaption; public uint dwStyle;
        public IntPtr lpszIcon; public IntPtr dwContextHelpId; public IntPtr lpfnMsgBoxCallback; public uint dwLanguageId;
    }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x, y; }
    public delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    public delegate void TimerProc(IntPtr h, uint msg, UIntPtr id, uint time);
    public delegate IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int MessageBoxIndirectW(ref MSGBOXPARAMS p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int MessageBoxW(IntPtr h, string text, string cap, uint type);
    [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint tid);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int c, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint a, uint b, ref RECT r, uint c);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] public static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint tid, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SetWindowText(IntPtr h, string s);
    [DllImport("user32.dll")] public static extern UIntPtr SetTimer(IntPtr h, UIntPtr id, uint ms, TimerProc fn);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] public static extern bool FlashWindow(IntPtr h, bool invert);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint p);
    // icons / message text of a box (used from the box's own thread)
    [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr h, int id);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SetDlgItemText(IntPtr h, int id, string s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibraryEx(string f, IntPtr h, uint fl);
    [DllImport("user32.dll")] public static extern IntPtr LoadImage(IntPtr h, IntPtr name, uint type, int cx, int cy, uint fl);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern IntPtr SetWindowLong32(IntPtr h, int i, IntPtr v);
    public static IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v) { return IntPtr.Size == 8 ? SetWindowLongPtr64(h, i, v) : SetWindowLong32(h, i, v); }
    [DllImport("user32.dll")] public static extern IntPtr CallWindowProcW(IntPtr prev, IntPtr h, uint m, IntPtr w, IntPtr l);
    // focus, native show/hide animations
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool AnimateWindow(IntPtr h, int ms, uint flags);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool RedrawWindow(IntPtr h, IntPtr rc, IntPtr rgn, uint flags);

    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    public const uint WM_CLOSE = 0x10, WM_QUIT = 0x12, WM_HOTKEY = 0x312;
}

// One native message box living on its own thread.
class Box
{
    public volatile IntPtr hwnd;
    public volatile bool dead, closing;
    public int W = 320, H = 160;
    public double x, y, vx, vy, t0, a, b, c, tx, ty, sx, sy, lit = -99;
    public int mode, scene, gx, gy;
    public bool prot, shown;
    public long z;
    public string text, cap;
    public uint style;
    public int icon;
    // pool bookkeeping for the show (Show.cs)
    public bool inUse, textMod;
    public double rel = -1, fadeDur, ph, hideT;
    public volatile bool revealLogged;
    public double revealedAt = -1e9;   // song time at which the box last went from invisible to visible (diagnostics)
    public int ico = -1, pubX = int.MinValue, pubY;
    IntPtr iconCur, iconReq;
    string textReq;
    int flashReq = -1, flashSent;
    int alphaReq = -1, alphaWant = -1;
    double alphaReqT;
    public static double Latency = 0.01;   // running average of reveal request -> applied, seconds (all boxes)
    // REAL boxes (not from the pool): the window is actually created on the note, so the system's own
    // open animation plays. The thread is started early and waits; MessageBoxIndirectW is called at
    // song time goAt (= note - measured creation latency - SHOWLAT).
    public bool real;
    public double goAt = -1e9, actAt = -1e9;
    public static double CreateLat = 0.045, CreateDev = 0.01;   // creation latency: running mean / mean deviation  // running average of MessageBoxIndirectW -> HCBT_ACTIVATE, seconds
    public const double SHOWLAT = 0.045;    // HCBT_ACTIVATE -> first frame of the open animation on screen
    double goT;
    // show-side flags: retire by rolling up to the title bar / take the focus when revealed / close instead of
    // going back to the pool (after minimize, maximize, freezing, new button texts ...)
    public bool roll, wantFocus, dispose;
    // size (0 = the box's own size), focus, ShowWindow, freeze and button requests, applied on the box's own thread
    volatile int wantW, wantH;
    int actReq, showReq = -1, pressReq = -1;   // set and taken with Interlocked
    int lastW, lastH;
    string[] btnReq;
    public volatile bool frozen;
    double freezeUntil;
    bool layered = true;
    public int CW { get { int w = wantW; return w > 0 ? w : W; } }
    public int CH { get { int h = wantH; return h > 0 ? h : H; } }
    static readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;
    public const int SHOW_SLIDE = 100, SHOW_FREEZE = 200;   // special show commands: AnimateWindow slide-in; stop pumping messages
    int lastX = int.MinValue, lastY = int.MinValue, alpha = -1;
    volatile int wantX = int.MinValue, wantY, raiseReq;
    string capReq;
    Native.HookProc proc;
    Native.WndProc sub;
    IntPtr oldProc;
    int pending;
    const uint WM_BOXWORK = 0x8000 /*WM_APP*/ + 0x37;
    IntPtr hook;

    public void Start()
    {
        Thread th = new Thread(Run, 256 * 1024);
        th.IsBackground = true;
        th.Start();
    }

    void Run()
    {
        try
        {
            proc = Hook;
            hook = Native.SetWindowsHookEx(5 /*WH_CBT*/, proc, IntPtr.Zero, Native.GetCurrentThreadId());
            Native.MSGBOXPARAMS p = new Native.MSGBOXPARAMS();
            p.cbSize = (uint)Marshal.SizeOf(typeof(Native.MSGBOXPARAMS));
            p.lpszText = text;
            p.lpszCaption = cap;
            // MB_USERICON with a stock icon: same look as MB_ICONERROR etc., but silent,
            // so the boxes don't play their own system sounds over the music.
            p.dwStyle = style | 0x80 /*MB_USERICON*/ | 0x40000 /*MB_TOPMOST*/;
            p.lpszIcon = new IntPtr(icon);
            if (real)
            {
                while (!closing && App.SongTime() < goAt - 0.002) Thread.Sleep(1);
                while (!closing && App.SongTime() < goAt) Thread.SpinWait(50);
                goT = App.SongTime();
            }
            if (!closing) Native.MessageBoxIndirectW(ref p);
        }
        catch { }
        dead = true;
        GC.KeepAlive(proc);
    }

    IntPtr Hook(int code, IntPtr w, IntPtr l)
    {
        if (code == 5 /*HCBT_ACTIVATE*/ && hwnd == IntPtr.Zero)
        {
            Native.RECT r;
            Native.GetWindowRect(w, out r);
            W = r.R - r.L; H = r.B - r.T;
            // invisible until its note (layered, alpha 0)
            Native.SetWindowLong(w, -20, Native.GetWindowLong(w, -20) | 0x80000 /*WS_EX_LAYERED*/);
            alpha = real || App.SongTime() >= t0 ? 255 : 0;
            if (real)
            {   // a real box is opaque from the start (layered at 255 still gets the open animation)
                actAt = App.SongTime();
                double cl = Math.Max(0.0, Math.Min(0.2, actAt - goT));
                CreateDev = CreateDev * 0.8 + Math.Abs(cl - CreateLat) * 0.2;
                CreateLat = CreateLat * 0.8 + Math.Min(cl, CreateLat + 0.08) * 0.2;
                revealedAt = actAt + SHOWLAT;
            }
            Native.SetLayeredWindowAttributes(w, 0, (byte)alpha, 2 /*LWA_ALPHA*/);
            int ix = (int)(x - W / 2), iy = (int)(y - H / 2);
            Native.SetWindowPos(w, IntPtr.Zero, ix, iy, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            lastX = ix; lastY = iy; lastW = W; lastH = H;
            // an icon requested before the window existed: set it now, and again in the first Work (the
            // message box may still set its own icon after this point)
            IntPtr ic0 = iconReq;
            if (ic0 != IntPtr.Zero) Native.SendMessage(Native.GetDlgItem(w, 20), 0x0170 /*STM_SETICON*/, ic0, IntPtr.Zero);
            // No timer: a timer per box (100+ boxes) floods the system and makes every window move slow.
            // Instead the dialog is subclassed and the show posts it one WM_BOXWORK whenever it has
            // something for it to do (coalesced: at most one in its queue, so WM_PAINT is never starved).
            sub = BoxProc;
            oldProc = Native.SetWindowLongPtr(w, -4 /*GWLP_WNDPROC*/, Marshal.GetFunctionPointerForDelegate(sub));
            hwnd = w;
            Wake();
            Native.UnhookWindowsHookEx(hook);
            if (closing) Native.PostMessage(w, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return new IntPtr(1);   // don't activate: the boxes never steal the focus
        }
        return Native.CallNextHookEx(hook, code, w, l);
    }

    // The box moves itself on its own thread (moving it from another thread floods its queue
    // and it never gets to repaint).
    IntPtr BoxProc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        if (m == WM_BOXWORK)
        {
            Interlocked.Exchange(ref pending, 0);
            try { Work(h); } catch { }
            return IntPtr.Zero;
        }
        return Native.CallWindowProcW(oldProc, h, m, w, l);
    }

    // PostMessage can block for a millisecond or more when the window manager is busy, so the
    // posting is done by a helper thread and the animation thread never waits for it.
    static readonly System.Collections.Concurrent.ConcurrentQueue<IntPtr> wakeQ = new System.Collections.Concurrent.ConcurrentQueue<IntPtr>();
    static readonly AutoResetEvent wakeEv = new AutoResetEvent(false);
    static Thread poster;
    public static int WakeCount;
    public static int[] OpCount = new int[7];   // diagnostics: raise, caption, icon, text, flash, move, alpha   // diagnostics: work messages posted so far
    public static int WakeBacklog { get { return wakeQ.Count; } }

    void Wake()
    {
        IntPtr h = hwnd;
        if (h == IntPtr.Zero || dead || Interlocked.Exchange(ref pending, 1) != 0) return;
        if (poster == null)
        {
            lock (wakeQ)
                if (poster == null)
                {
                    // several posters: a PostMessage can block for a while when the window manager is busy
                    for (int k = 0; k < 3; k++)
                    {
                        Thread pt = new Thread(delegate ()
                        {
                            while (true)
                            {
                                IntPtr w;
                                while (wakeQ.TryDequeue(out w)) Native.PostMessage(w, WM_BOXWORK, IntPtr.Zero, IntPtr.Zero);
                                wakeEv.WaitOne(5);
                            }
                        });
                        pt.IsBackground = true;
                        pt.Priority = ThreadPriority.AboveNormal;
                        pt.Start();
                        poster = pt;
                    }
                }
        }
        wakeQ.Enqueue(h);
        Interlocked.Increment(ref WakeCount);
        wakeEv.Set();
    }

    void Work(IntPtr h)
    {
        if (raiseReq != 0)
        {
            raiseReq = 0; Interlocked.Increment(ref OpCount[0]);
            Native.SetWindowPos(h, new IntPtr(-1) /*HWND_TOPMOST*/, 0, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
        }
        string c = Interlocked.Exchange(ref capReq, null);
        if (c != null) { Native.SetWindowText(h, c); Interlocked.Increment(ref OpCount[1]); }
        IntPtr ic = Interlocked.Exchange(ref iconReq, IntPtr.Zero);
        if (ic != IntPtr.Zero) Interlocked.Increment(ref OpCount[2]);
        if (ic != IntPtr.Zero) Native.SendMessage(Native.GetDlgItem(h, 20), 0x0170 /*STM_SETICON*/, ic, IntPtr.Zero);
        string tx = Interlocked.Exchange(ref textReq, null);
        if (tx != null) { Native.SetDlgItemText(h, 0xFFFF, tx); Interlocked.Increment(ref OpCount[3]); }
        int fw = Interlocked.Exchange(ref flashReq, -1);
        if (fw >= 0) { Native.FlashWindow(h, fw == 1); Interlocked.Increment(ref OpCount[4]); }   // TRUE: caption drawn in the other (active/inactive) state; FALSE: back
        string[] bt = Interlocked.Exchange(ref btnReq, null);
        if (bt != null)
            for (int k = 0; k + 1 < bt.Length; k += 2)
            {
                IntPtr bh = Native.GetDlgItem(h, int.Parse(bt[k]));
                if (bh != IntPtr.Zero) Native.SetWindowText(bh, bt[k + 1]);
            }
        int pr = Interlocked.Exchange(ref pressReq, -1);
        if (pr >= 0)
            foreach (int id in new int[] { 1, 6, 4, 2 })
            {
                IntPtr bh = Native.GetDlgItem(h, id);
                if (bh != IntPtr.Zero) { Native.SendMessage(bh, 0x00F3 /*BM_SETSTATE*/, new IntPtr(pr), IntPtr.Zero); break; }
            }
        int ix = wantX, iy = wantY, ww = wantW, wh = wantH;
        int tw = ww > 0 ? ww : W, th = wh > 0 ? wh : H;
        bool sz = tw != lastW || th != lastH;
        if (ix != int.MinValue && (ix != lastX || iy != lastY || sz))
        {
            lastX = ix; lastY = iy; lastW = tw; lastH = th; Interlocked.Increment(ref OpCount[5]);
            Native.SetWindowPos(h, IntPtr.Zero, ix, iy, tw, th, (sz ? 0 : Native.SWP_NOSIZE) | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        else if (sz)
        {
            lastW = tw; lastH = th; Interlocked.Increment(ref OpCount[5]);
            Native.SetWindowPos(h, IntPtr.Zero, 0, 0, tw, th, Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        // alpha last, so that a box is revealed where it should be (and on its own thread:
        // SetLayeredWindowAttributes on another thread's window costs milliseconds per call)
        int ar = Interlocked.Exchange(ref alphaReq, -1);
        if (ar >= 0 && ar < 255 && !layered)
        {   // translucency again after an unlayered effect
            Native.SetWindowLong(h, -20, Native.GetWindowLong(h, -20) | 0x80000);
            layered = true; alpha = -1;
        }
        if (ar >= 0 && ar != alpha)
        {
            if (alpha == 0)
            {
                revealedAt = App.SongTime();
                Latency = Latency * 0.85 + Math.Min(0.2, revealedAt - alphaReqT) * 0.15;
            }
            alpha = ar; Interlocked.Increment(ref OpCount[6]);
            Native.SetLayeredWindowAttributes(h, 0, (byte)ar, 2 /*LWA_ALPHA*/);
        }
        if (Interlocked.Exchange(ref actReq, 0) != 0 && alpha > 0) TakeFocus(h);
        int sc = Interlocked.Exchange(ref showReq, -1);
        if (sc == SHOW_SLIDE)
        {   // Windows 98 style: hidden, then slid in by AnimateWindow (needs a plain, non-layered window)
            Native.ShowWindow(h, 0);
            Unlayer(h);
            Native.AnimateWindow(h, 160, 0x40000 /*AW_SLIDE*/ | 0x4 /*AW_VER_POSITIVE*/);
            // the dialog's controls aren't always repainted after AnimateWindow
            Native.RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, 0x1 /*INVALIDATE*/ | 0x4 /*ERASE*/ | 0x80 /*ALLCHILDREN*/ | 0x100 /*UPDATENOW*/ | 0x400 /*FRAME*/);
        }
        else if (sc == SHOW_FREEZE)
        {   // stop pumping messages: after ~5 s Windows calls the box "(Not Responding)" and ghosts it
            Unlayer(h);
            // a dialog is only shown once its message queue first goes idle: make sure it is up before it stops
            if (!Native.IsWindowVisible(h)) Native.ShowWindow(h, 8 /*SW_SHOWNA*/);
            Native.RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x4 | 0x80 | 0x100 | 0x400);
            frozen = true;
            while (!closing && App.SongTime() < freezeUntil) Thread.Sleep(15);
            frozen = false;
        }
        else if (sc >= 0) Native.ShowWindow(h, sc);   // minimize into the taskbar / restore / maximize: DWM animates these
    }

    void Unlayer(IntPtr h)
    {
        if (!layered) return;
        Native.SetWindowLong(h, -20, Native.GetWindowLong(h, -20) & ~0x80000);
        layered = false; alpha = 255;
    }

    // Activate this box (Aero draws the active box's frame and caption differently: a spotlight).
    // Once one of our boxes is in the foreground, moving activation between our own windows is allowed;
    // the first time, the foreground thread's input is attached for the call.
    internal static void TakeFocus(IntPtr h)
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == h) return;
        uint pid = 0, ft = 0;
        if (fg != IntPtr.Zero) ft = Native.GetWindowThreadProcessId(fg, out pid);
        Interlocked.Increment(ref OpCount[0]);
        if (fg == IntPtr.Zero || pid == ownPid) { Native.SetForegroundWindow(h); return; }
        uint me = Native.GetCurrentThreadId();
        bool att = ft != 0 && ft != me && Native.AttachThreadInput(me, ft, true);
        Native.SetForegroundWindow(h);
        if (att) Native.AttachThreadInput(me, ft, false);
    }

    public void Activate() { if (dead || closing) return; Interlocked.Exchange(ref actReq, 1); Wake(); }
    public void Show(int cmd) { if (dead || closing) return; Interlocked.Exchange(ref showReq, cmd); Wake(); }
    public void Freeze(double untilSongTime) { if (dead || closing) return; freezeUntil = untilSongTime; Interlocked.Exchange(ref showReq, SHOW_FREEZE); Wake(); }
    // ids and texts, alternating: "1", "千本桜", "2", "キャンセル" ...
    public void SetButtons(params string[] idText) { Interlocked.Exchange(ref btnReq, idText); Wake(); }
    public void Press(bool down) { Interlocked.Exchange(ref pressReq, down ? 1 : 0); Wake(); }
    // resize (0, 0: back to the box's own size); takes effect with the next Move/Work
    public void Resize(int w, int h)
    {
        if (dead || closing) return;
        if (w <= 0 || h <= 0 || (w == W && h == H)) { w = 0; h = 0; }
        if (w == wantW && h == wantH) return;
        wantW = w; wantH = h;
        Wake();
    }

    public void Move(int ox, int oy)
    {
        if (dead || closing) return;
        int ix = (int)(x - CW / 2) + ox, iy = (int)(y - CH / 2) + oy;
        if (ix == wantX && iy == wantY) return;
        wantY = iy; wantX = ix;
        Wake();
    }

    public void SetAlpha(int a)
    {
        a = Math.Max(0, Math.Min(255, a));
        if (hwnd == IntPtr.Zero || dead || closing || a == alphaWant) return;
        alphaWant = a;
        alphaReqT = App.SongTime();
        Interlocked.Exchange(ref alphaReq, a);
        Wake();
    }

    // title-bar flash on/off, done on the box's own thread (FlashWindow sends the window a message)
    public void Flash() { SetFlash(true); }
    public void SetFlash(bool on)
    {
        int v = on ? 1 : 0;
        if (v == flashSent) return;
        flashSent = v;
        Interlocked.Exchange(ref flashReq, v);
        Wake();
    }

    // swap the icon (dialog item 20, an SS_ICON static) / the message text (item 0xFFFF) from the box's own thread
    public void SetIcon(IntPtr h)
    {
        if (h == IntPtr.Zero || h == iconCur) return;
        iconCur = h;
        Interlocked.Exchange(ref iconReq, h);
        Wake();
    }
    public void SetText(string s) { Interlocked.Exchange(ref textReq, s); Wake(); }
    public bool Ready { get { return hwnd != IntPtr.Zero && !dead && !closing; } }
    public int AlphaWanted { get { return alphaWant; } }   // the last alpha asked for (-1: never)

    public void Raise() { raiseReq = 1; Wake(); }
    // while frozen: ask Windows to bring it forward from a helper thread, which makes it show the ghost
    public static string LastPoke = "";
    public void PokeGhost()
    {
        IntPtr h = hwnd;
        if (h == IntPtr.Zero || !frozen) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                bool hung = Native.IsHungAppWindow(h);
                bool ok = Native.SetForegroundWindow(h);
                LastPoke = "hung=" + hung + " setfg=" + ok + " vis=" + Native.IsWindowVisible(h);
            }
            catch { }
        });
    }
    public void SetCaption(string c) { Interlocked.Exchange(ref capReq, c); Wake(); }

    public void Close()
    {
        if (closing) return;
        closing = true;
        IntPtr h = hwnd;
        if (h != IntPtr.Zero) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }
}

static partial class App
{
    // ------------------------------------------------------------------ song data
    const int SR = 44100;
    const int TRANS = 0;               // song.mid is already in the original key (D minor; the final chorus moves up to E minor)
    const double LEADIN = 1.7;         // the Windows Logon chord plays before the first note
    const double AHEAD = 0.35;         // boxes are created this long before their note
    static readonly double COL = 15.0 / 151.0;   // one 16th note at 151 BPM (song.mid's tempo)
    const string EVS = "006B3p00DH3p00IH3p00UH3p00bH3p00gL3p036B3p03DH3p03IH3p03UH3p03bH3p03gL3p064B2p06BH2p06GH2p06SH2p06ZH2p06eL2p086B3p08DH3p08IH3p08UH3p08bH3p08gL3p0B6B3p0BDH3p0BIH3p0BUH3p0BbH3p0BgL3p0E4B2p0EBH2p0EFH2p0ESH2p0EZH2p0EeL2p0G6B3p0GDH3p0GIH3p0GUH3p0GbH3p0GgL3p0J6B3p0JDH3p0JIH3p0JUH3p0JbH3p0JgL3p0M4B2p0MBH2p0MGH2p0MSH2p0MZH2p0MeL2p0O6B4p0ODH4p0OIH4p0OUH4p0ObH4p0OgL4p0S9B4p0SGH4p0SLH4p0SXH4p0SeH4p0SjL4p0W6B3p0WDH3p0WIH3p0WUH3p0WbH3p0WgL3p0Z6B3p0ZDH3p0ZIH3p0ZUH3p0ZbH3p0ZgL3p0c4B2p0cBH2p0cGH2p0cSH2p0cZH2p0ceL2p0e6B3p0eDH3p0eIH3p0eUH3p0ebH3p0egL3p0h6B3p0hDH3p0hIH3p0hUH3p0hbH3p0hgL3p0k4B2p0kBH2p0kGH2p0kSH2p0kZH2p0keL2p0m6B4p0mDH4p0mIH4p0mUH4p0mbH4p0mgL4p0q9B4p0qGH4p0qLH4p0qXH4p0qeH4p0qjL4p0uBB4p0uIH4p0uNH4p0uZH4p0ugH4p0ulL4p0yDB4p0ybH4p0yiH4p0ynL4p102B2k10QH2v10ZL2v129B2k12EH2k12SH2v12bL2v142B2k14UL1v15SL1v169B2k16EH2k16UL1v17SL1v184B2k18QH2v18ZL2v1ABB2k1AGH2k1ASH2v1AbL2v1C4B2k1CUL1v1DSL1v1EBB2k1EGH2k1EUL1v1FSL1v1G6B2k1GQH2v1GZL2v1IDB2k1IIH2k1ISH2v1IbL2v1K6B2k1KUL1v1LSL1v1MDB2k1MIH2k1MUL1v1NSL1v1O6B2k1OXL2v1QDB2k1QIH2k1QWL1v1RWH1v1RXL1v1S6B2k1SUL2v1UDB2k1UIH2k1USL2v1W2B2k1WQH2v1WZL2v1Y9B2k1YEH2k1YSH2v1YbL2v1a2B2k1aUL1v1bSL1v1c9B2k1cEH2k1cUL1v1dSL1v1e4B2k1eQH2v1eZL2v1gBB2k1gGH2k1gSH2v1gbL2v1i4B2k1iUL1v1jSL1v1kBB2k1kGH2k1kUL1v1lSL1v1m6B2k1mQH2v1mZL2v1oDB2k1oIH2k1oSH2v1obL2v1q6B2k1qXH2v1qeL2v1sDB2k1sIH2k1sbH2v1sjL2v1u6B2k1uiL1v1vjL1v1wDB2k1wIH2k1wiL1v1xgL1v1y6B2k1yeL2v1_DB2k1_IH2k1_bL2v202B2k20QH2v20ZL2v229B2k22EH2k22SH2v22bL2v242B2k24UL1v25SL1v269B2k26EH2k26UL1v27SL1v284B2k28QH2v28ZL2v2ABB2k2AGH2k2ASH2v2AbL2v2C4B2k2CUL1v2DSL1v2EBB2k2EGH2k2EUL1v2FSL1v2G6B2k2GQH2v2GZL2v2IDB2k2IIH2k2ISH2v2IbL2v2K6B2k2KUL1v2LSL1v2MDB2k2MIH2k2MUL1v2NSL1v2O6B2k2OXL2v2QDB2k2QIH2k2QWL1v2RWH1v2RXL1v2S6B2k2SUL2v2UDB2k2UIH2k2USL2v2W2B2k2WPH2v2WUL2v2Y9B2k2YEH2k2YSL1v2ZUL1v2a2B2k2aSH2v2aXL2v2c9B2k2cEH2k2cUL1v2dXL1v2e4B2k2eUH2v2eZL2v2gBB2k2gGH2k2gZL1v2hbL1v2i4B2k2ieL1v2jjL1v2kBB2k2kGH2k2keL1v2lgL1v2m6B3k2mDH3k2mIH3k2mjL2v2oiL1v2p6B3k2pDH3k2pIH3k2piH1v2pjL1v2qgL2v2s9B2k2sGH2k2sLH2k2seL2v2u6B4k2uDH4k2uIH4k2uUH4v2ubH4v2ugL4v2y6B4k2yDH4k2yIH4k2ygL2v2_jL2v302B2k30cH2v30lL2v329B2k32EH2k32eH2v32nL2v342B2k34gL1v35eL1v369B2k36EH2k36gL1v37eL1v384B2k38cH2v38lL2v3ABB2k3AGH2k3AeH2v3AnL2v3C4B2k3CgL1v3DeL1v3EBB2k3EGH2k3EgL1v3FeL1v3G6B2k3GcH2v3GlL2v3IDB2k3IIH2k3IeH2v3InL2v3K6B2k3KgL1v3LeL1v3MDB2k3MIH2k3MgL1v3NeL1v3O6B2k3OjL2v3QDB2k3QIH2k3QiL1v3RiH1v3RjL1v3S6B2k3SgL2v3UDB2k3UIH2k3UeL2v3W2B2k3WcH2v3WlL2v3Y9B2k3YEH2k3YeH2v3YnL2v3a2B2k3agL1v3beL1v3c9B2k3cEH2k3cgL1v3deL1v3e4B2k3ecH2v3elL2v3gBB2k3gGH2k3geH2v3gnL2v3i4B2k3igL1v3jeL1v3kBB2k3kGH2k3kgL1v3leL1v3m6B2k3mcH2v3mlL2v3oDB2k3oIH2k3oeH2v3onL2v3q6B2k3qjH2v3qqL2v3sDB2k3sIH2k3snH2v3svL2v3u6B2k3uuL1v3vvL1v3wDB2k3wIH2k3wuL1v3xsL1v3y6B2k3yqL2v3_DB2k3_IH2k3_nL2v402B2k40cH2v40lL2v429B2k42EH2k42eH2v42nL2v442B2k44gL1v45eL1v469B2k46EH2k46gL1v47eL1v484B2k48cH2v48lL2v4ABB2k4AGH2k4AeH2v4AnL2v4C4B2k4CgL1v4DeL1v4EBB2k4EGH2k4EgL1v4FeL1v4G6B2k4GcH2v4GlL2v4IDB2k4IIH2k4IeH2v4InL2v4K6B2k4KgL1v4LeL1v4MDB2k4MIH2k4MgL1v4NeL1v4O6B2k4OjL2v4QDB2k4QIH2k4QiL1v4RiH1v4RjL1v4S6B2k4SgL2v4UDB2k4UIH2k4UeL2v4W2B2k4WnL1v4XlL1v4Y9B2k4YEH2k4YnL1v4ZqL1v4a2B2k4asL1v4bqL1v4c9B2k4cEH2k4cnL1v4dlL1v4e4B2k4ebH2v4egL2v4gBB2k4gGH2k4geH2v4gjL2v4i4B2k4igH2v4ilL2v4kBB2k4kGH2k4kgH2v4knL2v4m6B3k4mDH3k4mIH3k4mbH3v4mgL3v4p6B3k4pDH3k4pIH3k4pbH3v4pgL3v4s9B2k4sGH2k4sLH2k4sZH2v4seL2v4u6B5k4uDH5k4uIH5k4uUH4v4ubH4v4ugL4v506B4k50IH4k50bH4v50gL4v546B3k54IH3k54bH3v54gL3v576B1k57ZH1v57eL1v58IB1k58bH2v58gL2v5A6B2k5AjL2v5C6B4k5CIH4k5CjL2v5ElL2v5G2B4k5GEH4k5GbH4v5GgL4v5K2B4k5KEH4k5KbH3v5KgL3v5NZH1v5NeL1v5O4B4k5OGH4k5ObH2v5OgL2v5QeL2v5S4B4k5SGH4k5SbL2v5UeL2v5W6B4k5WIH4k5WbH4v5WgL4v5a6B3k5aIH3k5abH3v5agL3v5d6B1k5dZH1v5deL1v5eIB1k5ebH2v5egL2v5g6B2k5gjL2v5i6B4k5iIH4k5ilL2v5knL2v5m2B4k5mEH4k5mgH4v5mnL4v5q2B4k5qEH4k5qeH2v5qlL2v5snL1v5tlL1v5u4B4k5uGH4k5ueH4v5ujL4v5y4B4k5yGH4k5ybH4v5ygL4v606B4k60IH4k60bH4v60gL4v646B3k64IH3k64bH3v64gL3v676B1k67ZH1v67eL1v68IB1k68bH2v68gL2v6A6B2k6AjL2v6C6B4k6CIH4k6CjL2v6ElL2v6G2B4k6GEH4k6GbH4v6GgL4v6K2B4k6KEH4k6KbH3v6KgL3v6NZH1v6NeL1v6O4B4k6OGH4k6ObH2v6OgL2v6QeL2v6S4B4k6SGH4k6SeL2v6UbL2v6W6B4k6WIH4k6WbH4v6WgL4v6a6B3k6aIH3k6abH3v6agL3v6d6B1k6dZH1v6deL1v6eIB1k6ebH2v6egL2v6g6B2k6gjL2v6i6B4k6iIH4k6ilL2v6knL2v6m2B4p6mEH4p6mgH4v6mnL4v6q2B4p6qEH4p6qeH2v6qlL2v6snL1v6tlL1v6u4B4p6uGH4p6ueH4v6ujL4v6y4B4p6yGH4p6ybH4v6ygL4v70EB4p70LH4p70QH4p70bH4v70jL4v74EB4p74LH4p74QH4p74ZH4v74iL4v78EB4p78LH4p78QH4p78XH4v78gL4v7CEB4p7CLH4p7CQH4p7CWH4v7CeL4v7G9B4p7GGH4p7GLH4p7GXH2v7GeL2v7IeL1v7JgL1v7K9B4p7KGH4p7KLH4p7KbL2v7MZL2v7O9B4p7OGH4p7OLH4p7OXH8v7ObL8v7S9B4p7SGH4p7SLH4p7WBB4p7WIH4p7WNH4p7WUH2v7WbL2v7YeL2v7aBB4p7aIH4p7aNH4p7agL4v7e4B4p7eBH4p7eGH4p7eeH4v7elL4v7i4B4p7iBH4p7iGH4p7ibH4v7iiL4v7m6B4p7mDH4p7mIH4p7mbH4v7mgH4v7mjL4v7q6B4p7qDH4p7qIH4p7qiL2v7seL2v7u6B4p7uDH4p7uIH4p7ubH8v7ugL8v7y4B4p7yBH4p7yGH4p80EB4p80LH4p80QH4p80bH4v80jL4v84EB4p84LH4p84QH4p84ZH4v84iL4v88EB4p88LH4p88QH4p88XH4v88gL4v8CEB4p8CLH4p8CQH4p8CWH4v8CeL4v8G9B4p8GGH4p8GLH4p8GXH2v8GeL2v8IeL1v8JgL1v8K9B4p8KGH4p8KLH4p8KbL2v8MZL2v8O9B4p8OGH4p8OLH4p8OXH4v8ObL4v8S9B4p8SGH4p8SLH4p8SWH2v8SbL2v8UeL2v8WBB2p8WIH2p8WNH2p8WZH2v8WgL2v8YBB4p8YIH4p8YNH4p8YZH4v8YgL4v8cBB2p8cIH2p8cNH2p8cZH2v8cgL2v8eBB4p8eIH4p8eNH4p8ebH2v8ejL2v8iBB4p8iIH4p8iNH4p8idH4v8ilL4v8mDB4p8mKH4p8mPH4p8mWH8v8mdH8v8miL8v8qDB2p8qKH2p8qPH2p8sDB2p8sKH2p8sPH2p8yDB2k8yIH2k8ybH2v8ygL2v8_GB2k8_LH2k8_eH2v8_jL2v906B2k90gH3v90lL3v92DB2k92IH2k93gH3v93lL3v946B2k96DB2k96IH2k96jH2v96nL2v982B2k98jH4v98nL4v9A9B2k9AEH2k9C2B2k9E9B2k9EEH2k9EjH2v9EnL2v9G4B2k9GlH2v9GqL2v9IBB2k9IGH2k9IlH2v9IsL2v9K4B2k9KeH2v9KlL2v9MBB2k9MGH2k9MeH2v9MjL2v9O9B2k9OeH4v9OjH4v9OnL4v9QGB2k9QLH2k9S9B2k9SbH2v9SgL2v9UGB2k9ULH2k9UeH2v9UjL2v9W6B2k9WgH3v9WlL3v9YDB2k9YIH2k9ZgH3v9ZlL3v9a6B2k9cDB2k9cIH2k9cjH2v9cnL2v9e2B2k9ejH4v9enL4v9g9B2k9gEH2k9i2B2k9k9B2k9kEH2k9kjH2v9knL2v9m4B2k9mlH2v9moL2v9oBB2k9oGH2k9ojH2v9onL2v9q4B2k9qiH2v9qlL2v9sBB2k9sGH2k9seH2v9sjL2v9u9B2k9ueH4v9ujL4v9wGB2k9wLH2k9y9B2k9ybH2v9ygL2v9_GB2k9_LH2k9_eH2v9_jL2vA06B2kA0gH3vA0lL3vA2DB2kA2IH2kA3gH3vA3lL3vA46B2kA6DB2kA6IH2kA6jH2vA6nL2vA82B2kA8jH4vA8nL4vAA9B2kAAEH2kAC2B2kAE9B2kAEEH2kAEjH2vAEnL2vAG4B2kAGlH2vAGqL2vAIBB2kAIGH2kAIlH2vAIsL2vAK4B2kAKeH2vAKlL2vAMBB2kAMGH2kAMeH2vAMjL2vAO9B2kAOeH4vAOjH4vAOnL4vAQGB2kAQLH2kAS9B2kASbH2vASgL2vAUGB2kAULH2kAUeH2vAUjL2vAW6B2kAWjH4vAWoL4vAYDB2kAYIH2kAa6B2kAaiH4vAanL4vAcDB2kAcIH2kAe2B2kAegH4vAelL4vAg9B2kAgEH2kAi2B2kAieH4vAijL4vAk9B2kAkEH2kAm2B4kAm9H4kAmEH4kAmgH2vAmlL2vAonL2vAq4B4kAqBH4kAqGH4kAqiL2vAseL2vAu6B4kAuDH4kAuIH4kAuUH4vAubH4vAugL4vAyDB2pAyIH2pAybH2vAygL2vA_GB2pA_LH2pA_eH2vA_jL2vB06B2pB0gH3vB0lL3vB2DB2pB2IH2pB3gH3vB3lL3vB46B2pB6DB2pB6IH2pB6jH2vB6nL2vB82B2pB8jH4vB8nL4vBA9B2pBAEH2pBC2B2pBE9B2pBEEH2pBEjH2vBEnL2vBG4B2pBGlH2vBGqL2vBIBB2pBIGH2pBIlH2vBIsL2vBK4B2pBKeH2vBKlL2vBMBB2pBMGH2pBMeH2vBMjL2vBO9B2pBOeH4vBOjH4vBOnL4vBQGB2pBQLH2pBS9B2pBSbH2vBSgL2vBUGB2pBULH2pBUeH2vBUjL2vBW6B2pBWgH3vBWlL3vBYDB2pBYIH2pBZgH3vBZlL3vBa6B2pBcDB2pBcIH2pBcjH2vBcnL2vBe2B2pBejH4vBenL4vBg9B2pBgEH2pBi2B2pBk9B2pBkEH2pBkjH2vBknL2vBm4B2pBmlH2vBmoL2vBoBB2pBoGH2pBojH2vBonL2vBq4B2pBqiH2vBqlL2vBsBB2pBsGH2pBseH2vBsjL2vBu9B2pBueH4vBujL4vBwGB2pBwLH2pBy9B2pBybH2vBygL2vB_GB2pB_LH2pB_eH2vB_jL2vC06B2pC0gH3vC0lL3vC2DB2pC2IH2pC3gH3vC3lL3vC46B2pC6DB2pC6IH2pC6jH2vC6nL2vC82B2pC8jH4vC8nL4vCA9B2pCAEH2pCC2B2pCE9B2pCEEH2pCEjH2vCEnL2vCG4B2pCGlH2vCGqL2vCIBB2pCIGH2pCIlH2vCIsL2vCK4B2pCKeH2vCKlL2vCMBB2pCMGH2pCMeH2vCMjL2vCO9B2pCOeH2vCOjH2vCOnL2vCQGB2pCQLH2pCS9B2pCSbH2vCSgL2vCUGB2pCULH2pCUeH2vCUjL2vCW6B2pCWjH2vCWoL2vCYDB2pCYIH2pCa6B2pCaiH4vCanL4vCcDB2pCcIH2pCe2B2pCegH4vCelL4vCg9B2pCgEH2pCi2B2pCieH4vCijL4vCk9B2pCkEH2pCm2B4pCm9H4pCmEH4pCmgH2vCmlL2vCoeH2vCojL2vCq4B4pCqBH4pCqGH4pCqiH2vCqnL2vCslH2vCsqL2vCu6B4pCuDH4pCuIH4pCugH8vCunH8vCusL8vD02B2zD0cH2vD0lL2vD29B2zD2EH2zD2eH2vD2nL2vD42B2zD4gL1vD5eL1vD69B2zD6EH2zD6gL1vD7eL1vD84B2zD8cH2vD8lL2vDABB2zDAGH2zDAeH2vDAnL2vDC4B2zDCgL1vDDeL1vDEBB2zDEGH2zDEgL1vDFeL1vDG6B2zDGcH2vDGlL2vDIDB2zDIIH2zDIeH2vDInL2vDK6B2zDKgL1vDLeL1vDMDB2zDMIH2zDMgL1vDNeL1vDO6B2zDOjL2vDQDB2zDQIH2zDQiL1vDRiH1vDRjL1vDS6B2zDSgL2vDUDB2zDUIH2zDUeL2vDW2B2zDWcH2vDWlL2vDY9B2zDYEH2zDYeH2vDYnL2vDa2B2zDagL1vDbeL1vDc9B2zDcEH2zDcgL1vDdeL1vDe4B2zDecH2vDelL2vDgBB2zDgGH2zDgeH2vDgnL2vDi4B2zDigL1vDjeL1vDkBB2zDkGH2zDkgL1vDleL1vDm6B2zDmcH2vDmlL2vDoDB2zDoIH2zDoeH2vDonL2vDq6B2zDqjH2vDqqL2vDsDB2zDsIH2zDsnH2vDsvL2vDu6B2zDuuL1vDvvL1vDwDB2zDwIH2zDwuL1vDxsL1vDy6B2zDyqL2vD_DB2zD_IH2zD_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_GB2kI_LH2kI_eH2vI_jL2vJ06B2kJ0gH3vJ0lL3vJ2DB2kJ2IH2kJ3gH3vJ3lL3vJ46B2kJ6DB2kJ6IH2kJ6jH2vJ6nL2vJ82B2kJ8jH4vJ8nL4vJA9B2kJAEH2kJC2B2kJE9B2kJEEH2kJEjH2vJEnL2vJG4B2kJGlH2vJGqL2vJIBB2kJIGH2kJIlH2vJIsL2vJK4B2kJKeH2vJKlL2vJMBB2kJMGH2kJMeH2vJMjL2vJO9B2kJOeH4vJOjH4vJOnL4vJQGB2kJQLH2kJS9B2kJSbH2vJSgL2vJUGB2kJULH2kJUeH2vJUjL2vJW6B2kJWgH3vJWlL3vJYDB2kJYIH2kJZgH3vJZlL3vJa6B2kJcDB2kJcIH2kJcjH2vJcnL2vJe2B2kJejH4vJenL4vJg9B2kJgEH2kJi2B2kJk9B2kJkEH2kJkjH2vJknL2vJm4B2kJmlH2vJmoL2vJoBB2kJoGH2kJojH2vJonL2vJq4B2kJqiH2vJqlL2vJsBB2kJsGH2kJseH2vJsjL2vJu9B2kJueH4vJujL4vJwGB2kJwLH2kJy9B2kJybH2vJygL2vJ_GB2kJ_LH2kJ_eH2vJ_jL2vK06B2kK0gH3vK0lL3vK2DB2kK2IH2kK3gH3vK3lL3vK46B2kK6DB2kK6IH2kK6jH2vK6nL2vK82B2kK8jH4vK8nL4vKA9B2kKAEH2kKC2B2kKE9B2kKEEH2kKEjH2vKEnL2vKG4B2kKGlH2vKGqL2vKIBB2kKIGH2kKIlH2vKIsL2vKK4B2kKKeH2vKKlL2vKMBB2kKMGH2kKMeH2vKMjL2vKO9B2kKOeH4vKOjH4vKOnL4vKQGB2kKQLH2kKS9B2kKSbH2vKSgL2vKUGB2kKULH2kKUeH2vKUjL2vKW6B2kKWjH4vKWoL4vKYDB2kKYIH2kKa6B2kKaiH4vKanL4vKcDB2kKcIH2kKe2B2kKegH4vKelL4vKg9B2kKgEH2kKi2B2kKieH4vKijL4vKk9B2kKkEH2kKm2B4kKm9H4kKmEH4kKmgH2vKmlL2vKonL2vKq4B4kKqBH4kKqGH4kKqiL2vKseL2vKu6B4kKuDH4kKuIH4kKuUH4vKubH4vKugL4vKyDB2kKyIH2kKybH2vKygL2vK_GB2kK_LH2kK_eH2vK_jL2vL06B2kL0gH3vL0lL3vL2DB2kL2IH2kL3gH3vL3lL3vL46B2kL6DB2kL6IH2kL6jH2vL6nL2vL82B2kL8jH4vL8nL4vLA9B2kLAEH2kLC2B2kLE9B2kLEEH2kLEjH2vLEnL2vLG4B2kLGlH2vLGqL2vLIBB2kLIGH2kLIlH2vLIsL2vLK4B2kLKeH2vLKlL2vLMBB2kLMGH2kLMeH2vLMjL2vLO9B2kLOeH4vLOjH4vLOnL4vLQGB2kLQLH2kLS9B2kLSbH2vLSgL2vLUGB2kLULH2kLUeH2vLUjL2vLW6B2kLWgH3vLWlL3vLYDB2kLYIH2kLZgH3vLZlL3vLa6B2kLcDB2kLcIH2kLcjH2vLcnL2vLe2B2kLejH4vLenL4vLg9B2kLgEH2kLi2B2kLk9B2kLkEH2kLkjH2vLknL2vLm4B2kLmlH2vLmoL2vLoBB2kLoGH2kLojH2vLonL2vLq4B2kLqiH2vLqlL2vLsBB2kLsGH2kLseH2vLsjL2vLu9B2kLueH4vLujL4vLwGB2kLwLH2kLy9B2kLybH2vLygL2vL_GB2kL_LH2kL_eH2vL_jL2vM06B2kM0gH3vM0lL3vM2DB2kM2IH2kM3gH3vM3lL3vM46B2kM6DB2kM6IH2kM6jH2vM6nL2vM82B2kM8jH4vM8nL4vMA9B2kMAEH2kMC2B2kME9B2kMEEH2kMEjH2vMEnL2vMG4B2kMGlH2vMGqL2vMIBB2kMIGH2kMIlH2vMIsL2vMK4B2kMKeH2vMKlL2vMMBB2kMMGH2kMMeH2vMMjL2vMO9B2kMOeH2vMOjH2vMOnL2vMQGB2kMQLH2kMS9B2kMSbH2vMSgL2vMUGB2kMULH2kMUeH2vMUjL2vMW6B2kMWjH2vMWoL2vMYDB2kMYIH2kMa6B2kMaiH4vManL4vMcDB2kMcIH2kMe2B2kMegH4vMelL4vMg9B2kMgEH2kMi2B2kMieH4vMijL4vMk9B2kMkEH2kMm2B4kMm9H4kMmEH4kMmgH2vMmlL2vMoeH2vMojL2vMq4B4kMqBH4kMqGH4kMqiH2vMqnL2vMslH2vMsqL2vMu6B4kMuDH4kMuIH4kMugH8vMunH8vMusL8vMy6B2kMyDH2kMyIH2kM_6B2kM_DH2kM_IH2kN09B8kN0IH8kN0nH1vN0sL1vN2nH2vN2sL2vN4nH2vN4sL2vN6nH2vN6sL2vN82B8kN8EH8kN8nH2vN8sL2vNAnH2vNAsL2vNCsL1vNDqL1vNEnL2vNG4B8kNGGH8kNGgH2vNGlL2vNIgH2vNIlL2vNKgH2vNKlL2vNMgH2vNMlL2vNO6B8kNOIH8kNOgH2vNOlL2vNQgH2vNQlL2vNSlL1vNTjL1vNUgL2vNW6B8kNWIH8kNWbH2vNWgL2vNYbH2vNYgL2vNabH2vNagL2vNcbH2vNcgL2vNe2B8kNeEH8kNebH2vNegL2vNgbH2vNggL2vNigL1vNjeL1vNkbL2vNm4B2kNmZL2vNoGB2kNobL1vNpZL1vNq6B2kNqbL1vNreL1vNsGB2kNsgL1vNtjL1vNu5B2kNugL1vNvjH1vNvnL1vNwHB2kNwsL1vNxvL1vNy5B2kNyuL2vN_HB2kN_sL1vN-uL1vO06B2kO0nL1vO1jL1vO2DB2kO2IH2kO2gL1vO3nL2vO46B2kO5nL1vO6DB2kO6IH2kO6jL1vO7gL1vO86B2kO8nL1vO9jL1vOADB2kOAIH2kOAgL1vOBnL2vOC6B2kODnL1vOEDB2kOEIH2kOEjL1vOFgL1vOG7B2kOGoL1vOHlL1vOIEB2kOIJH2kOIgL1vOJoL2vOK7B2kOLoL1vOMEB2kOMJH2kOMlL1vONgL1vOO7B2kOOoL1vOPlL1vOQEB2kOQJH2kOQgL1vORoL2vOS7B2kOToL1vOUEB2kOUJH2kOUlL1vOVgL1vOW2B2kOWoL1vOXjL1vOY9B2kOYEH2kOYgL1vOZoL2vOa2B2kOboL1vOc9B2kOcEH2kOcjL1vOdgL1vOe2B2kOeoL1vOfjL1vOg9B2kOgEH2kOggL1vOhoL2vOi2B2kOjoL1vOk9B2kOkEH2kOkjL1vOlgL1vOm4B2kOmlL1vOniL1vOoBB2kOoGH2kOoeL1vOplL2vOq4B2kOrlL1vOsBB2kOsGH2kOsiL1vOteL1vOu5B2kOunL1vOviL1vOwCB2kOwHH2kOweL1vOxnL2vOy5B2kOznL1vO_CB2kO_HH2kO_iL1vO-eL1vP06B2kP0nL1vP1gL1vP2DB2kP2IH2kP2jL1vP3nL1vP46B2kP4sL1vP5nL1vP6DB2kP6IH2kP6jL1vP7gL1vP86B2kP8nL1vP9gL1vPADB2kPAIH2kPAjL1vPBnL1vPC6B2kPCvL1vPDsH1vPDuL1vPEDB2kPEIH2kPEqL1vPFnL1vPG7B2kPGoL1vPHgL1vPIEB2kPIJH2kPIlL1vPJoL1vPK7B2kPKsL1vPLoL1vPMEB2kPMJH2kPMlL1vPNgL1vPO7B2kPOoL1vPPgL1vPQEB2kPQJH2kPQlL1vPRoL1vPS7B2kPSxL1vPTuH1vPTvL1vPUEB2kPUJH2kPUsL1vPVoL1vPW2B2kPWoL1vPXgL1vPY9B2kPYEH2kPYjL1vPZoL1vPa2B2kPavL1vPboL1vPc9B2kPcEH2kPcsL1vPdvL1vPe2B2kPe_L1vPfxL1vPg9B2kPgEH2kPgsL1vPhoL1vPi2B2kPioL1vPjlL1vPk9B2kPkEH2kPkgL1vPlcL1vPm4B2kPmQL1vPnTL1vPoBB2kPoGH2kPoWL1vPpZL1vPq4B2kPqTL1vPrWL1vPsBB2kPsGH2kPsZL1vPtcL1vPu5B2kPuWL1vPvZL1vPwCB2kPwHH2kPwcL1vPxfL1vPy5B2kPybL2vP_CB2kP_HH2kP_nL2vQ02B2kQ0oL1vQ1nL1vQ29B2kQ2EH2kQ2lL1vQ3oL1vQ42B2kQ4nL1vQ5lL1vQ69B2kQ6EH2kQ6nL1vQ7lL1vQ84B2kQ8nL1vQ9lL1vQABB2kQAGH2kQAjL1vQBnL1vQC4B2kQClL1vQDjL1vQEBB2kQEGH2kQElL1vQFjL1vQG6B2kQGlL1vQHjL1vQIDB2kQIIH2kQIiL1vQJlL1vQK6B2kQKjL1vQLiL1vQMDB2kQMIH2kQMjL1vQNiL1vQO6B2kQOgL4vQQDB2kQQIH2kQS6B2kQUDB2kQUIH2kQW2B2kQWPH2vQWUL2vQY9B2kQYEH2kQYSH2vQYXL2vQa2B2kQaUH2vQaZL2vQc9B2kQcEH2kQcWH2vQcbL2vQe4B2kQeWH2vQebL2vQgBB2kQgGH2kQgZH2vQgeL2vQi4B2kQiiL1vQjiH1vQjjL1vQkBB2kQkGH2kQkgL1vQleL1vQm6B2kQmeH4vQmjL4vQoDB2kQoIH2kQq6B2kQqgH2vQqlL2vQsDB2kQsIH2kQsbH8vQsgL8vQu6B2kQwDB2kQwIH2kQy6B2kQ_DB2kQ_IH2kR02B2kR0PH2vR0UL2vR29B2kR2EH2kR2NH2vR2SL2vR42B2kR4SH2vR4XL2vR69B2kR6EH2kR6PH2vR6UL2vR84B2kR8UH2vR8ZL2vRABB2kRAGH2kRASH2vRAXL2vRC4B2kRCWH2vRCbL2vREBB2kREGH2kREUH2vREZL2vRG6B2kRGZH2vRGeL2vRIDB2kRIIH2kRIUH2vRIbL2vRK6B2kRKeH2vRKjL2vRMDB2kRMIH2kRMZH2vRMeL2vRO6B2kRObH4vROgL4vRQDB2kRQIH2kRS6B2kRUDB2kRUIH2kRW2B2kRWjL2vRY9B2kRYEH2kRYgL1vRZcL1vRa2B2kRaXL1vRbcL1vRc9B2kRcEH2kRcgL1vRdjL1vRe8B2kRelL2vRgBB2kRgGH2kRgiL1vRhgL1vRi8B2kRicL1vRjeL1vRkBB2kRkGH2kRkiL1vRllL1vRm6B4kRmDH4kRmIH4kRmgH3vRmnL3vRpeH3vRplL3vRs6B2kRsDH2kRsIH2kRsgH2vRsnL2vRu6B4kRuDH4kRuIH4kRugH8vRunL8vRy6B4kRyDH4kRyIH4kS0EB4kS0LH4kS0QH4kS0bH4vS0jL4vS4EB4kS4LH4kS4QH4kS4ZH4vS4iL4vS8EB4kS8LH4kS8QH4kS8XH4vS8gL4vSCEB4kSCLH4kSCQH4kSCWH4vSCeL4vSG9B4kSGGH4kSGLH4kSGXH2vSGeL2vSIeL1vSJgL1vSK9B4kSKGH4kSKLH4kSKbL2vSMZL2vSO9B4kSOGH4kSOLH4kSOXH8vSObL8vSS9B4kSSGH4kSSLH4kSWBB4kSWIH4kSWNH4kSWUH2vSWbL2vSYeL2vSaBB4kSaIH4kSaNH4kSagL4vSe4B4kSeBH4kSeGH4kSeeH4vSelL4vSi4B4kSiBH4kSiGH4kSibH4vSiiL4vSm6B4kSmDH4kSmIH4kSmbH4vSmgH4vSmjL4vSq6B4kSqDH4kSqIH4kSqiL2vSseL2vSu6B4kSuDH4kSuIH4kSubH8vSugL8vSy4B4kSyBH4kSyGH4kT0EB4kT0LH4kT0QH4kT0bH4vT0jL4vT4EB4kT4LH4kT4QH4kT4ZH4vT4iL4vT8EB4kT8LH4kT8QH4kT8XH4vT8gL4vTCEB4kTCLH4kTCQH4kTCWH4vTCeL4vTG9B4kTGGH4kTGLH4kTGXH2vTGeL2vTIeL1vTJgL1vTK9B4kTKGH4kTKLH4kTKbL2vTMZL2vTO9B4kTOGH4kTOLH4kTOXH4vTObL4vTS9B4kTSGH4kTSLH4kTSWH2vTSbL2vTUeL2vTWBB2kTWIH2kTWNH2kTWZH2vTWgL2vTYBB4kTYIH4kTYNH4kTYZH4vTYgL4vTcBB2kTcIH2kTcNH2kTcZH2vTcgL2vTeBB4kTeIH4kTeNH4kTebH2vTejL2vTiBB4kTiIH4kTiNH4kTidH4vTilL4vTmDB4kTmKH4kTmPH4kTmWH8vTmdH8vTmiL8vTqDB2kTqKH2kTqPH2kTsDB2kTsKH2kTsPH2kTybH2vTygL2vT_eH2vT_jL2vU0PH8kU0UH8kU0lL3vU3lL3vU6nL2vU8LB8kU8QH8kU8nL4vUEnL2vUGNH8kUGSH8kUGqL2vUIsL2vUKlL2vUMjL2vUOSH8kUOXH8kUOnL4vUSgL2vUUjL2vUWPH8kUWUH8kUWlL3vUZlL3vUcnL2vUeLB8kUeQH8kUenL4vUknL2vUmNH8kUmSH8kUmoL2vUonL2vUqlL2vUsjL2vUuSH8kUuXH8kUujL4vUygL2vU_jL2vV0PH8kV0UH8kV0lL3vV3lL3vV6nL2vV8LB8kV8QH8kV8nL4vVEnL2vVGNH8kVGSH8kVGqL2vVIsL2vVKlL2vVMjL2vVOSH8kVOXH8kVOnL4vVSgL2vVUjL2vVWPH8kVWUH8kVWoL4vVanL4vVeLB8kVeQH8kVelL4vVijL4vVmEB4kVmLH4kVmQH4kVmlL2vVonL2vVqGB4kVqNH4kVqSH4kVqlL2vVsnL2vVuIB4kVuPH4kVuUH4kVunL4vVydH2vVyiL2vV_gH2vV_lL2vW08B2kW0iH3vW0nL3vW2FB2kW2KH2kW3iH3vW3nL3vW48B2kW6FB2kW6KH2kW6lH2vW6pL2vW84B2kW8lH4vW8pL4vWABB2kWAGH2kWC4B2kWEBB2kWEGH2kWElH2vWEpL2vWG6B2kWGnH2vWGsL2vWIDB2kWIIH2kWInH2vWIuL2vWK6B2kWKgH2vWKnL2vWMDB2kWMIH2kWMgH2vWMlL2vWOBB2kWOdH4vWOkH4vWOpL4vWQIB2kWQNH2kWSBB2kWSdH2vWSiL2vWUIB2kWUNH2kWUgH2vWUlL2vWW8B2kWWiH3vWWnL3vWYFB2kWYKH2kWZiH3vWZnL3vWa8B2kWcFB2kWcKH2kWclH2vWcpL2vWe4B2kWelH4vWepL4vWgBB2kWgGH2kWi4B2kWkBB2kWkGH2kWklH2vWkpL2vWm6B2kWmnH2vWmqL2vWoDB2kWoIH2kWolH2vWopL2vWq6B2kWqkH2vWqnL2vWsDB2kWsIH2kWsgH2vWslL2vWuBB2kWugH4vWulL4vWwIB2kWwNH2kWyBB2kWydH2vWyiL2vW_IB2kW_NH2kW_gH2vW_lL2vX08B2kX0iH3vX0nL3vX2FB2kX2KH2kX3iH3vX3nL3vX48B2kX6FB2kX6KH2kX6lH2vX6pL2vX84B2kX8lH4vX8pL4vXABB2kXAGH2kXC4B2kXEBB2kXEGH2kXElH2vXEpL2vXG6B2kXGnH2vXGsL2vXIDB2kXIIH2kXInH2vXIuL2vXK6B2kXKgH2vXKnL2vXMDB2kXMIH2kXMgH2vXMlL2vXOBB2kXOdH4vXOkH4vXOpL4vXQIB2kXQNH2kXSBB2kXSdH2vXSiL2vXUIB2kXUNH2kXUgH2vXUlL2vXW8B2kXWlH4vXWqL4vXYFB2kXYKH2kXa8B2kXakH4vXapL4vXcFB2kXcKH2kXe4B2kXeiH4vXenL4vXgBB2kXgGH2kXi4B2kXigH4vXilL4vXkBB2kXkGH2kXm4B4kXmBH4kXmGH4kXmiH2vXmnL2vXogH2vXolL2vXq6B4kXqDH4kXqIH4kXqkH2vXqpL2vXslH2vXssL2vXu8B4kXuFH4kXuKH4kXuiH8vXupH8vXuuL8vXy8B2kXyFH2kXyKH2kX_8B2kX_FH2kX_KH2kY04B2kY0SH2vY0bL2vY2BB2kY2GH2kY2UH2vY2dL2vY44B2kY4WL1vY5UL1vY6BB2kY6GH2kY6WL1vY7UL1vY86B2kY8SH2vY8bL2vYADB2kYAIH2kYAUH2vYAdL2vYC6B2kYCWL1vYDUL1vYEDB2kYEIH2kYEWL1vYFUL1vYG8B2kYGSH2vYGbL2vYIFB2kYIKH2kYIUH2vYIdL2vYK8B2kYKWL1vYLUL1vYMFB2kYMKH2kYMWL1vYNUL1vYO8B2kYOZL2vYQFB2kYQKH2kYQYL1vYRYH1vYRZL1vYS8B2kYSWL2vYUFB2kYUKH2kYUUL2vYW4B2kYWSH2vYWbL2vYYBB2kYYGH2kYYUH2vYYdL2vYa4B2kYaWL1vYbUL1vYcBB2kYcGH2kYcWL1vYdUL1vYe6B2kYeSH2vYebL2vYgDB2kYgIH2kYgUH2vYgdL2vYi6B2kYiWL1vYjUL1vYkDB2kYkIH2kYkWL1vYlUL1vYm8B2kYmSH2vYmbL2vYoFB2kYoKH2kYoUH2vYodL2vYq8B2kYqZH2vYqgL2vYsFB2kYsKH2kYsdH2vYslL2vYu8B2kYukL1vYvlL1vYwFB2kYwKH2kYwkL1vYxiL1vYy8B2kYygL2vY_FB2kY_KH2kY_dL2vZ04B2kZ0SH2vZ0bL2vZ2BB2kZ2GH2kZ2UH2vZ2dL2vZ44B2kZ4WL1vZ5UL1vZ6BB2kZ6GH2kZ6WL1vZ7UL1vZ86B2kZ8SH2vZ8bL2vZADB2kZAIH2kZAUH2vZAdL2vZC6B2kZCWL1vZDUL1vZEDB2kZEIH2kZEWL1vZFUL1vZG8B2kZGSH2vZGbL2vZIFB2kZIKH2kZIUH2vZIdL2vZK8B2kZKWL1vZLUL1vZMFB2kZMKH2kZMWL1vZNUL1vZO8B2kZOZL2vZQFB2kZQKH2kZQYL1vZRYH1vZRZL1vZS8B2kZSWL2vZUFB2kZUKH2kZUUL2vZW4B2kZWRH2vZWWL2vZYBB2kZYGH2kZYUL1vZZWL1vZa4B2kZaUH2vZaZL2vZcBB2kZcGH2kZcWL1vZdZL1vZe6B2kZeWH2vZebL2vZgDB2kZgIH2kZgbL1vZhdL1vZi6B2kZigL1vZjlL1vZkDB2kZkIH2kZkgL1vZliL1vZm8B3kZmFH3kZmKH3kZmlL2vZokL1vZp8B3kZpFH3kZpKH3kZpkH1vZplL1vZqiL2vZsBB2kZsIH2kZsNH2kZsgL2vZu8B4kZuFH4kZuKH4kZuWH4vZudH4vZuiL4vZy8B4kZyFH4kZyKH4kZyiL2vZ_lL2va04B2ka0eH2va0nL2va2BB2ka2GH2ka2gH2va2pL2va44B2ka4iL1va5gL1va6BB2ka6GH2ka6iL1va7gL1va86B2ka8eH2va8nL2vaADB2kaAIH2kaAgH2vaApL2vaC6B2kaCiL1vaDgL1vaEDB2kaEIH2kaEiL1vaFgL1vaG8B2kaGeH2vaGnL2vaIFB2kaIKH2kaIgH2vaIpL2vaK8B2kaKiL1vaLgL1vaMFB2kaMiL1vaNgL1vaO8B2kaOlL2vaQFB2kaQKH2kaQkL1vaRkH1vaRlL1vaS8B2kaSiL2vaUFB2kaUKH2kaUgL2vaW4B2kaWeH2vaWnL2vaYBB2kaYGH2kaYgH2vaYpL2vaa4B2kaaiL1vabgL1vacBB2kacGH2kaciL1vadgL1vae6B2kaeeH2vaenL2vagDB2kagIH2kaggH2vagpL2vai6B2kaiiL1vajgL1vakDB2kakIH2kakiL1valgL1vam8B2kameH2vamnL2vaoFB2kaoKH2kaogH2vaopL2vaq8B2kaqlH2vaqsL2vasFB2kasKH2kaspH2vasxL2vau8B2kauwL1vavxL1vawFB2kawKH2kawwL1vaxuL1vay8B2kaysL2va_FB2ka_KH2ka_pL2vb04B2kb0eH2vb0nL2vb2BB2kb2GH2kb2gH2vb2pL2vb44B2kb4iL1vb5gL1vb6BB2kb6GH2kb6iL1vb7gL1vb86B2kb8eH2vb8nL2vbADB2kbAIH2kbAgH2vbApL2vbC6B2kbCiL1vbDgL1vbEDB2kbEIH2kbEiL1vbFgL1vbG8B2kbGeH2vbGnL2vbIFB2kbIKH2kbIgH2vbIpL2vbK8B2kbKiL1vbLgL1vbMFB2kbMiL1vbNgL1vbO8B2kbOlL2vbQFB2kbQKH2kbQkL1vbRkH1vbRlL1vbS8B2kbSiL2vbUFB2kbUKH2kbUgL2vbW4B2kbWpL1vbXnL1vbYBB2kbYGH2kbYpL1vbZsL1vba4B2kbauL1vbbsL1vbcBB2kbcGH2kbcpL1vbdnL1vbe6B2kbedH2vbeiL2vbgDB2kbgIH2kbggH2vbglL2vbi6B2kbiiH2vbinL2vbkDB2kbkIH2kbkiH2vbkpL2vbm8B3kbmFH3kbmKH3kbmWH3vbmdH3vbmiL3vbp8B3kbpFH3kbpKH3kbpWH3vbpdH3vbpiL3vbsBB2kbsIH2kbsNH2kbsUH2vbsbH2vbsgL2vbu8B4kbuFH4kbuKH4kbuWH4vbudH4vbuiL4vby8B4kbyFH4kbyKH4kc08B3kc0FH3kc0KH3kc0WH3vc0dH3vc0iL3vc38B3kc3FH3kc3KH3kc3WH3vc3dH3vc3iL3vc6BB2kc6IH2kc6NH2kc6UH2vc6bH2vc6gL2vc88B4kc8FH4kc8KH4kc8WH4vc8dH4vc8iL4v";
    const int NCOLS = 2444;
    const int LASTCOL = 2440;
    const string ALPH = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_-";
    static int NEV;
    static int[] evC, evP, evD;   // column (16th), MIDI pitch, duration in 16ths
    static char[] evR, evT;       // role L/H/B, source track p piano / v violin / k koto / z pizzicato / c cello

    // ------------------------------------------------------------------ song map (bars of 16 columns, from song.mid)
    const int BAR_STOMP = 0;      // piano 3-3-2 chord stomp, D minor (no violin)
    const int BAR_RIFF = 4;       // main riff on violin, koto, pizzicato bass
    const int BAR_RIFF2 = 12;     // main riff doubled by piano
    const int BAR_VERSE = 20;     // verse 1
    const int BAR_PRE = 28;       // pre-chorus 1 (Bb F ... build)
    const int BAR_CHORUS = 36;    // chorus 1, 16 bars
    const int BAR_INTER = 52;     // interlude: main riff again
    const int BAR_VERSE2 = 60;    // verse 2
    const int BAR_PRE2 = 68;      // pre-chorus 2
    const int BAR_CHORUS2 = 76;   // chorus 2, 16 bars
    const int BAR_TRANS = 92;     // repeated-note build (D D D D ... G G G G)
    const int BAR_BRIDGE = 96;    // fast 16th arpeggios (96-107), lead-in 108-111
    const int BAR_PRE3 = 112;     // pre-chorus 3
    const int BAR_QUIET = 120;    // breakdown: chorus melody alone, sparse
    const int BAR_FINAL = 128;    // final chorus, modulated up a whole step (E minor)
    const int BAR_OUTRO = 136;    // main riff in E minor, last note in bar 151
    const int BAR_END = 152;

    // ------------------------------------------------------------------ texts
    static readonly string[] CAPS = { "Error", "千本桜.exe", "Microsoft Windows", "Windows Explorer", "SAKURA.exe",
        "Warning", "VOCALOID.exe", "Explorer.exe", "MIKU39.DLL", "Windows Media Player", "Senbonzakura" };
    static readonly string[] MSGS = {
        "This program has performed an illegal operation\nand will be shut down.",
        "A required file, SAKURA.DLL, was not found.",
        "Not enough memory to display 1,000 cherry blossoms.",
        "Cannot find 'C:\\WINDOWS\\SENBON.SYS'.",
        "The operation completed successfully.",
        "General protection fault in KERNEL.EXE.",
        "HATSUNE!",
        "MIKU!",
        "Your voice could not reach here.",
        "Invalid page fault in module MIKU39.DLL.",
        "Not enough windows.",
        "Explorer.exe has stopped responding to the rhythm.",
        "Disk full. Delete some sakura and try again.",
        "The memory could not be \"bloomed\".",
        "System is dangerously low on resources.",
        "Are you sure you want to fall 1,000 times?",
        "An unknown error has occurred.",
        "Stack overflow in module SENBON.VXD.",
        "Cherry blossom buffer overrun.",
        "Windows cannot open this file: 夜桜.mid",
        "Exit without saving?",
        "Your petals have been successfully deleted.",
        "Do you want to save changes to 千本桜?",
        "千本桜 is not responding.",
    };
    static readonly string[] NOTE = { "C", "C#", "D", "Eb", "E", "F", "F#", "G", "G#", "A", "Bb", "B" };
    static readonly uint[] STYLES = { 0, 0, 0, 0, 1 /*OKCANCEL*/, 1, 5 /*RETRYCANCEL*/, 3 /*YESNOCANCEL*/ };
    const int IDI_HAND = 32513, IDI_QUESTION = 32514, IDI_EXCLAMATION = 32515, IDI_ASTERISK = 32516;

    // ------------------------------------------------------------------ state
    static readonly Random rnd = new Random();
    static readonly List<Box> boxes = new List<Box>();
    static readonly Stopwatch clock = new Stopwatch();
    static double clockOffset;
    static int X0, Y0, SW, SH;   // work area
    static double T, CC, PULSE, KICK, SNARE;
    static int curScene = -1, prepScene = -1, evI, lastCrash = -1;
    static double sceneT0;
    static long zc;
    static int errCount;
    static double glitchUntil = -1, finaleAt = -1;
    static Box hero1, hero2;
    static double heroLX, heroLY;
    static int bloomK, cascK, cascCol, spiralK, gridC, gridR;
    static Box[] bloomSlots = new Box[30], grid;
    static uint mainTid;
    static bool mute, auto, debugLog, noLoad;
    static string dumpPath;
    // the show's scene table (start bar, scene type) is in Show.cs.in
    static readonly int[] CRASHBARS = { 4, 12, 20, 28, 36, 44, 52, 60, 68, 76, 84, 92, 96, 104, 112, 128, 132, 136, 144, 152 };
    static readonly int[] RISERBARS = { 4, 12, 36, 52, 76, 96, 112, 128 };

    // per-voice loudness envelopes (100 Hz) used to drive the visuals: kick, snare, hat, bass, harmony, melody
    const int ENVHZ = 100;
    static float[][] env = new float[6][];

    public static double SongTime() { return clock.Elapsed.TotalSeconds + clockOffset - LEADIN; }

    [STAThread]
    static int Main(string[] args)
    {
        try { Native.SetProcessDPIAware(); } catch { }
        AppDomain.CurrentDomain.UnhandledException += delegate (object o, UnhandledExceptionEventArgs e)
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "senbonzakura_error.txt"), e.ExceptionObject.ToString() + "\r\n"); } catch { }
        };
        Native.timeBeginPeriod(1);
        double seekBar = 0;
        foreach (string a in args)
        {
            string s = a.ToLowerInvariant().TrimStart('/', '-');
            if (s == "auto") auto = true;
            else if (s == "mute") mute = true;
            else if (s == "log") debugLog = true;
            else if (s == "noload") noLoad = true;
            else if (s.StartsWith("dump=")) dumpPath = a.Substring(a.IndexOf('=') + 1);
            else if (s.StartsWith("seek=")) double.TryParse(s.Substring(5), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out seekBar);
        }
        Decode();
        Native.RECT wa = new Native.RECT();
        Native.SystemParametersInfo(0x30 /*SPI_GETWORKAREA*/, 0, ref wa, 0);
        X0 = wa.L; Y0 = wa.T; SW = wa.R - wa.L; SH = wa.B - wa.T;

        double seekSec = seekBar > 0 ? LEADIN + seekBar * 16 * COL : 0;
        // the opening "Loading SAKURA.exe..." dialog (skipped when seeking, for testing)
        bool useLoader = dumpPath == null && seekBar <= 0 && !noLoad;
        if (useLoader) StartLoader();
        if (dumpPath == null) StartPool();   // build the hidden boxes while the song renders
        byte[] wav = RenderSong(seekSec);
        if (dumpPath != null) { File.WriteAllBytes(dumpPath, wav); return 0; }
        clockOffset = seekSec;
        while (evI < NEV && evC[evI] < seekBar * 16) evI++;

        mainTid = Native.GetCurrentThreadId();
        Native.RegisterHotKey(IntPtr.Zero, 1, 0x4000 /*MOD_NOREPEAT*/, 0x1B /*VK_ESCAPE*/);
        Thread anim = new Thread(delegate ()
        {
            try { Animate(wav, useLoader); }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "senbonzakura_error.txt"), ex.ToString() + "\r\n"); } catch { }
                Native.PostThreadMessage(mainTid, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        });
        anim.IsBackground = true;
        if (useLoader) anim.SetApartmentState(ApartmentState.STA);
        anim.Start();
        Native.MSG m;
        string why = "quit";
        while (Native.GetMessage(out m, IntPtr.Zero, 0, 0) > 0)
        {
            if (m.message == Native.WM_HOTKEY) { why = "esc"; break; }
        }
        if (debugLog) try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "senbonzakura_error.txt"), "exit: " + why + " at T=" + T + "\r\n"); } catch { }
        Native.UnregisterHotKey(IntPtr.Zero, 1);
        Environment.Exit(0);
        return 0;
    }

    static void Decode()
    {
        NEV = EVS.Length / 6;
        evC = new int[NEV]; evP = new int[NEV]; evD = new int[NEV]; evR = new char[NEV]; evT = new char[NEV];
        for (int i = 0; i < NEV; i++)
        {
            int o = i * 6;
            evC[i] = ALPH.IndexOf(EVS[o]) * 64 + ALPH.IndexOf(EVS[o + 1]);
            evP[i] = ALPH.IndexOf(EVS[o + 2]) + 32;
            evR[i] = EVS[o + 3];
            evD[i] = ALPH.IndexOf(EVS[o + 4]);
            evT[i] = EVS[o + 5];
        }
    }

    static string NoteName(int midi) { return NOTE[midi % 12] + (midi / 12 - 1); }

}
