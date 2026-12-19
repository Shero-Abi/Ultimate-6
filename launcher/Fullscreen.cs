using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;

namespace Coast;

// Maximize is the launcher's fullscreen. Windows 11 never treats a maximized
// window as fullscreen, so the taskbar stays on top of it. Instead the launcher
// becomes a borderless, non-resizable window that covers exactly the monitor it
// is on, in device pixels, the way games do; the shell then hides the taskbar
// while the launcher is active. Restoring returns to the previous window bounds.
public partial class Shell
{
    const int MONITOR_DEFAULTTONEAREST=2;
    const uint SWP_NOZORDER=0x0004, SWP_NOACTIVATE=0x0010, SWP_FRAMECHANGED=0x0020;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window,int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor,ref MONITORINFO info);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int cx,int cy,uint flags);

    [ComImport, Guid("602D4995-B13A-429b-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList2 {
        void HrInit(); void AddTab(IntPtr hwnd); void DeleteTab(IntPtr hwnd); void ActivateTab(IntPtr hwnd); void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd,[MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }
    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    class TaskbarList { }

    bool fullscreen;
    Rect windowed;
    ITaskbarList2? taskbar;
    IntPtr Handle=>new WindowInteropHelper(this).Handle;

    protected override void OnSourceInitialized(EventArgs e) {
        base.OnSourceInitialized(e);
        // Double-click on the caption, Win + Up and snapping to the top edge all
        // maximize through the system. Route every one of them to fullscreen.
        StateChanged+=(_,_)=>{
            if(WindowState!=WindowState.Maximized)return;
            WindowState=WindowState.Normal;
            Dispatcher.BeginInvoke(()=>SetFullscreen(true));
        };
    }

    void ToggleFullscreen()=>SetFullscreen(!fullscreen);

    void SetFullscreen(bool on) {
        if(on==fullscreen || Handle==IntPtr.Zero)return;
        var chrome=WindowChrome.GetWindowChrome(this);
        if(on) {
            var info=new MONITORINFO{Size=Marshal.SizeOf<MONITORINFO>()};
            if(!GetMonitorInfo(MonitorFromWindow(Handle,MONITOR_DEFAULTTONEAREST),ref info))return;
            windowed=RestoreBounds.IsEmpty?new Rect(Left,Top,Width,Height):new Rect(Left,Top,ActualWidth,ActualHeight);
            fullscreen=true;
            ResizeMode=ResizeMode.NoResize;
            chrome.ResizeBorderThickness=new Thickness(0);
            chrome.CaptionHeight=0;
            var m=info.Monitor;
            SetWindowPos(Handle,IntPtr.Zero,m.Left,m.Top,m.Right-m.Left,m.Bottom-m.Top,SWP_NOZORDER|SWP_FRAMECHANGED);
        } else {
            fullscreen=false;
            ResizeMode=ResizeMode.CanResize;
            chrome.ResizeBorderThickness=new Thickness(6);
            chrome.CaptionHeight=32;
            Left=windowed.Left;Top=windowed.Top;Width=windowed.Width;Height=windowed.Height;
        }
        MarkFullscreen(on);
        Zoom.Content=on?"\uE923":"\uE922";
        ApplyTexts();
    }

    // Tell the shell explicitly as well, so the taskbar drops behind the launcher
    // whenever it is the active window.
    void MarkFullscreen(bool on) {
        try {
            if(taskbar==null){ taskbar=(ITaskbarList2)new TaskbarList(); taskbar.HrInit(); }
            taskbar.MarkFullscreenWindow(Handle,on);
        } catch(COMException) { } catch(InvalidCastException) { }
    }
}
