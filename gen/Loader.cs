using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// The opening: a real Windows task dialog "Loading SAKURA.exe..." with the system progress bar. It loads for
// real (the song renders and the hidden message boxes are created meanwhile), gets stuck at 48 %, then its
// thread stops pumping messages so Windows turns it into a "(Not Responding)" ghost. After it closes, wait for
// the user to dismiss the crash dialog and show both follow-up windows before starting playback.
static class TD
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int Callback(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, IntPtr data);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct CONFIG
    {
        public uint cbSize;
        public IntPtr hwndParent, hInstance;
        public uint dwFlags, dwCommonButtons;
        public IntPtr pszWindowTitle, hMainIcon, pszMainInstruction, pszContent;
        public uint cButtons;
        public IntPtr pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public IntPtr pRadioButtons;
        public int nDefaultRadioButton;
        public IntPtr pszVerificationText, pszExpandedInformation, pszExpandedControlText, pszCollapsedControlText,
            hFooterIcon, pszFooter;
        public Callback pfCallback;
        public IntPtr lpCallbackData;
        public uint cxWidth;
    }

    [DllImport("comctl32.dll")] public static extern int TaskDialogIndirect(ref CONFIG c, out int button, out int radio, out bool verify);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc fn, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int InternalGetWindowText(IntPtr h, StringBuilder s, int n);   // never sends a message (the loader is hung)
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("kernel32.dll", EntryPoint = "Sleep")] public static extern void NativeSleep(uint ms);   // never pumps messages

    public const uint TDF_ALLOW_DIALOG_CANCELLATION = 0x0008, TDF_SHOW_PROGRESS_BAR = 0x0200, TDF_CALLBACK_TIMER = 0x0800;
    public const uint TDCBF_CANCEL_BUTTON = 0x0008;
    public const uint TDN_CREATED = 0, TDN_BUTTON_CLICKED = 2, TDN_TIMER = 4, TDN_DESTROYED = 5;
    public const uint TDM_CLICK_BUTTON = 0x400 + 102, TDM_SET_PROGRESS_BAR_RANGE = 0x400 + 105,
        TDM_SET_PROGRESS_BAR_POS = 0x400 + 106, TDM_SET_ELEMENT_TEXT = 0x400 + 108;
    public const int TDE_CONTENT = 0;
}

static partial class App
{
    const string LOADER_TITLE = "SAKURA.exe";
    const int STUCK_AT = 48;
    static readonly double[] LOAD_T = { 0.0, 0.35, 0.8, 1.15, 1.7, 2.1, 2.45, 2.9, 3.2, 3.55, 3.85 };
    static readonly int[] LOAD_P = { 0, 3, 9, 13, 15, 23, 30, 35, 42, 46, STUCK_AT };
    static readonly string[] LOAD_STAGE = {
        "Loading SAKURA.DLL...", "Loading MIKU39.DLL...", "Unpacking petals (132/1000)...",
        "Unpacking petals (716/1000)...", "Unpacking petals (1000/1000)...", "Blooming..." };

    static IntPtr loaderHwnd;
    static volatile bool loaderFreeze, loaderFrozen, loaderClose;
    static readonly ManualResetEvent loaderUp = new ManualResetEvent(false);
    static readonly ManualResetEvent loaderDown = new ManualResetEvent(false);
    static TD.Callback loaderCb;
    static Stopwatch loaderSw;
    static int loaderStage = -1;

    static void LoaderText(IntPtr h, int element, string s)
    {
        IntPtr p = Marshal.StringToHGlobalUni(s);
        try { TD.SendMessage(h, TD.TDM_SET_ELEMENT_TEXT, (IntPtr)element, p); } finally { Marshal.FreeHGlobal(p); }
    }

    static int LoaderCallback(IntPtr h, uint msg, IntPtr w, IntPtr l, IntPtr data)
    {
        if (msg == TD.TDN_CREATED)
        {
            loaderHwnd = h;
            Native.RECT rc;
            Native.GetWindowRect(h, out rc);
            Native.SetWindowPos(h, new IntPtr(-1) /*TOPMOST*/, X0 + (SW - (rc.R - rc.L)) / 2, Y0 + (SH - (rc.B - rc.T)) / 2 - 40, 0, 0,
                Native.SWP_NOSIZE);
            Box.TakeFocus(h);
            TD.SendMessage(h, TD.TDM_SET_PROGRESS_BAR_RANGE, IntPtr.Zero, (IntPtr)(100 << 16));
            loaderSw = Stopwatch.StartNew();
            loaderUp.Set();
        }
        else if (msg == TD.TDN_TIMER)
        {
            if (loaderClose) return 0;
            double t = loaderSw.Elapsed.TotalSeconds;
            int k = 0;
            while (k + 1 < LOAD_T.Length && LOAD_T[k + 1] <= t) k++;
            TD.SendMessage(h, TD.TDM_SET_PROGRESS_BAR_POS, (IntPtr)LOAD_P[k], IntPtr.Zero);
            int stage = Math.Min(LOAD_STAGE.Length - 1, LOAD_P[k] * LOAD_STAGE.Length / (STUCK_AT + 1));
            if (stage != loaderStage) { loaderStage = stage; LoaderText(h, TD.TDE_CONTENT, LOAD_STAGE[stage]); }
            if (loaderFreeze && !loaderFrozen)
            {
                // the hang: this thread stops pumping messages until the intro closes the loader
                // (a managed WaitOne would pump messages on this STA thread, and Windows would never see it hang)
                loaderFrozen = true;
                while (!loaderClose) TD.NativeSleep(5);
                TD.PostMessage(h, TD.TDM_CLICK_BUTTON, (IntPtr)2 /*IDCANCEL*/, IntPtr.Zero);
            }
        }
        else if (msg == TD.TDN_BUTTON_CLICKED)
        {
            return loaderClose ? 0 : 1;   // S_FALSE: Cancel does nothing while "loading"
        }
        return 0;
    }

    // Start loading in parallel with rendering. RunIntro waits for the dialog.
    static void StartLoader()
    {
        Thread th = new Thread(delegate ()
        {
            IntPtr title = Marshal.StringToHGlobalUni(LOADER_TITLE);
            IntPtr instr = Marshal.StringToHGlobalUni("Loading SAKURA.exe...");
            IntPtr content = Marshal.StringToHGlobalUni(LOAD_STAGE[0]);
            try
            {
                loaderCb = LoaderCallback;
                TD.CONFIG c = new TD.CONFIG();
                c.cbSize = (uint)Marshal.SizeOf(typeof(TD.CONFIG));
                c.dwFlags = TD.TDF_SHOW_PROGRESS_BAR | TD.TDF_CALLBACK_TIMER | TD.TDF_ALLOW_DIALOG_CANCELLATION;
                c.dwCommonButtons = TD.TDCBF_CANCEL_BUTTON;
                c.pszWindowTitle = title;
                c.pszMainInstruction = instr;
                c.pszContent = content;
                c.pfCallback = loaderCb;
                c.cxWidth = 230;
                int b, r; bool v;
                Marshal.ThrowExceptionForHR(TD.TaskDialogIndirect(ref c, out b, out r, out v));
            }
            catch (Exception ex) { Log("loader failed: " + ex.Message); }
            finally
            {
                loaderHwnd = IntPtr.Zero;
                loaderDown.Set();
                loaderUp.Set();
                Marshal.FreeHGlobal(title); Marshal.FreeHGlobal(instr); Marshal.FreeHGlobal(content);
            }
        });
        th.IsBackground = true;
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
    }

    // is Windows showing the "(Not Responding)" ghost for the loader yet?
    static bool LoaderGhosted()
    {
        bool found = false;
        StringBuilder sb = new StringBuilder(256);
        TD.EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            if (!TD.IsWindowVisible(h)) return true;
            sb.Length = 0;
            TD.InternalGetWindowText(h, sb, 256);
            string s = sb.ToString();
            if (s.StartsWith(LOADER_TITLE) && s.Length > LOADER_TITLE.Length + 3) { found = true; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Called synchronously before playback. The main thread still listens for Esc.
    static IntPtr[] RunIntro()
    {
        loaderUp.WaitOne();
        if (loaderHwnd == IntPtr.Zero) throw new InvalidOperationException("Loading dialog failed to open.");
        while (loaderSw.Elapsed.TotalSeconds < LOAD_T[LOAD_T.Length - 1] + 1.3) Thread.Sleep(20);
        loaderFreeze = true;
        while (!loaderFrozen)
            if (loaderDown.WaitOne(20)) throw new InvalidOperationException("Loading dialog closed before the freeze.");
        Stopwatch hang = Stopwatch.StartNew();
        // Windows ghosts a window whose thread has ignored messages for 5 s; nudge it so the ghost appears promptly
        double nextPoke = 5.2;
        bool ghost = false;
        while (hang.Elapsed.TotalSeconds < 12)
        {
            if (LoaderGhosted()) { ghost = true; break; }
            if (hang.Elapsed.TotalSeconds >= nextPoke)
            {
                IntPtr h = loaderHwnd;
                bool hung = h != IntPtr.Zero && TD.IsHungAppWindow(h);
                Log("loader poke t=" + hang.Elapsed.TotalSeconds.ToString("F1") + " hung=" + hung + " fg=" + (Native.GetForegroundWindow() == h));
                if (hung) Box.TakeFocus(h);
                nextPoke += 0.7;
            }
            Thread.Sleep(30);
        }
        Log("loader: ghost=" + ghost + " after " + hang.Elapsed.TotalSeconds.ToString("F1") + " s of hang");
        Thread.Sleep(1200);   // let the ghost sink in

        // the loader "crashes": it wakes up and closes
        loaderClose = true;
        loaderDown.WaitOne();
        Thread.Sleep(350);

        WaitForCrashDismissal();
        Thread.Sleep(1100);
        IntPtr e2 = PopError("SAKURA.exe could not be closed.\n\nThe cherry blossoms are already falling.",
            "Microsoft Windows", 0x30 /*ICONWARNING*/, -14, -14, null, false);
        Thread.Sleep(3300);
        IntPtr e3 = PopError("SAKURA.exe running fallback process.\n\nThis cannot be undone.",
            "SAKURA.exe", 0x10 /*ICONERROR*/, 14, 14, null, false);
        Thread.Sleep(600);
        Log("Intro complete at " + loaderSw.ElapsedMilliseconds + " ms");
        return new IntPtr[] { e2, e3 };
    }

    const int CRASH_BTN = 100;
    static void WaitForCrashDismissal()
    {
        IntPtr title = Marshal.StringToHGlobalUni("SAKURA.exe");
        IntPtr instr = Marshal.StringToHGlobalUni("SAKURA.exe has stopped working");
        IntPtr content = Marshal.StringToHGlobalUni("A problem caused the program to stop working correctly. " +
            "Windows will close the program and notify you if a solution is available.");
        IntPtr btnText = Marshal.StringToHGlobalUni("Close program");
        IntPtr btn = Marshal.AllocHGlobal(4 + IntPtr.Size);   // TASKDIALOG_BUTTON (packed): int id, PCWSTR text
        try
        {
            Marshal.WriteInt32(btn, 0, CRASH_BTN);
            Marshal.WriteIntPtr(btn, 4, btnText);
            TD.Callback crashCb = delegate (IntPtr h, uint msg, IntPtr w, IntPtr l, IntPtr data)
            {
                if (msg == TD.TDN_CREATED)
                {
                    Native.RECT rc;
                    Native.GetWindowRect(h, out rc);
                    Native.SetWindowPos(h, new IntPtr(-1) /*TOPMOST*/, X0 + (SW - (rc.R - rc.L)) / 2, Y0 + (SH - (rc.B - rc.T)) / 2 - 40, 0, 0,
                        Native.SWP_NOSIZE);
                    Box.TakeFocus(h);
                }
                else if (auto && msg == TD.TDN_TIMER && w.ToInt64() >= 2500)
                {
                    TD.PostMessage(h, TD.TDM_CLICK_BUTTON, (IntPtr)CRASH_BTN, IntPtr.Zero);
                }
                return 0;
            };
            TD.CONFIG c = new TD.CONFIG();
            c.cbSize = (uint)Marshal.SizeOf(typeof(TD.CONFIG));
            c.dwFlags = TD.TDF_ALLOW_DIALOG_CANCELLATION;
            if (auto) c.dwFlags |= TD.TDF_CALLBACK_TIMER;
            c.pszWindowTitle = title;
            c.pszMainInstruction = instr;
            c.pszContent = content;
            c.cButtons = 1;
            c.pButtons = btn;
            c.nDefaultButton = CRASH_BTN;
            c.pfCallback = crashCb;
            int b, r; bool v;
            // This modal call returns only after dismissal. A failed dialog cannot start playback.
            Marshal.ThrowExceptionForHR(TD.TaskDialogIndirect(ref c, out b, out r, out v));
            if (b != CRASH_BTN && b != 2 /*IDCANCEL*/) throw new InvalidOperationException("Unexpected crash dialog result.");
        }
        finally
        {
            Marshal.FreeHGlobal(btn); Marshal.FreeHGlobal(btnText);
            Marshal.FreeHGlobal(title); Marshal.FreeHGlobal(instr); Marshal.FreeHGlobal(content);
        }
    }

    // a real message box on its own thread, centred on the work area (+dx, dy), optionally focused and with a
    // relabelled OK button. Returns its window once it is on screen. Muted runs (testing) use a silent icon.
    static IntPtr PopError(string text, string cap, uint icon, int dx, int dy, string okText, bool focus)
    {
        IntPtr result = IntPtr.Zero;
        ManualResetEvent up = new ManualResetEvent(false);
        Thread th = new Thread(delegate ()
        {
            IntPtr hk = IntPtr.Zero;
            Native.HookProc hp = null;
            hp = delegate (int code, IntPtr wnd, IntPtr l)
            {
                if (code == 5 /*HCBT_ACTIVATE*/)
                {
                    Native.RECT rc;
                    Native.GetWindowRect(wnd, out rc);
                    Native.SetWindowPos(wnd, IntPtr.Zero, X0 + (SW - (rc.R - rc.L)) / 2 + dx, Y0 + (SH - (rc.B - rc.T)) / 2 + dy - 40, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOZORDER);
                    if (okText != null) Native.SetDlgItemText(wnd, 1 /*IDOK*/, okText);
                    Native.UnhookWindowsHookEx(hk);
                    result = wnd;
                    up.Set();
                    return IntPtr.Zero;
                }
                return Native.CallNextHookEx(hk, code, wnd, l);
            };
            hk = Native.SetWindowsHookEx(5, hp, IntPtr.Zero, Native.GetCurrentThreadId());
            Native.MSGBOXPARAMS p = new Native.MSGBOXPARAMS();
            p.cbSize = (uint)Marshal.SizeOf(typeof(Native.MSGBOXPARAMS));
            p.lpszText = text;
            p.lpszCaption = cap;
            if (mute)
            {   // MB_USERICON with the stock icon: same look, no system sound
                p.dwStyle = 0x80 | 0x40000 /*TOPMOST*/;
                p.lpszIcon = new IntPtr(icon == 0x30 ? 32515 : icon == 0x40 ? 32516 : 32513);
            }
            else p.dwStyle = icon | 0x40000 /*TOPMOST*/;
            Native.MessageBoxIndirectW(ref p);
            GC.KeepAlive(hp);
            up.Set();
        });
        th.IsBackground = true;
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        up.WaitOne();
        if (result == IntPtr.Zero) throw new InvalidOperationException("Intro message box failed to open.");
        // HCBT_ACTIVATE can precede visibility. Start the next delay only once the box is on screen.
        while (TD.IsWindow(result) && !TD.IsWindowVisible(result)) Thread.Sleep(10);
        if (TD.IsWindow(result))
        {
            Native.RedrawWindow(result, IntPtr.Zero, IntPtr.Zero, 0x1 /*INVALIDATE*/ | 0x80 /*ALLCHILDREN*/ | 0x100 /*UPDATENOW*/);
            if (focus) Box.TakeFocus(result);
            Log(cap + " shown at " + loaderSw.ElapsedMilliseconds + " ms");
        }
        return result;
    }
}
