using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Input;
using System.Runtime.InteropServices.WindowsRuntime;

namespace RemoteDesk.WinUI;

public sealed partial class DeviceDetail : UserControl
{
    private readonly DispatcherQueueTimer timer;
    private readonly SavedDevice device;
    private readonly Func<string?> localId;
    internal event EventHandler? RemoveRequested;
    private ControllerSession? session;
    private WriteableBitmap? bitmap;
    private Task? stopping;
    private uint? captured;

    internal DeviceDetail(SavedDevice device, Func<string?> localId)
    {
        this.device = device;
        this.localId = localId;
        InitializeComponent();
        DeviceName.Text = device.Name;
        DeviceIdText.Text = "设备 ID  " + device.Id;
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(30);
        timer.Tick += (_, _) => RefreshFrame();
    }

    internal Task LeaveAsync()
    {
        IsEnabled = false;
        Code.Password = "";
        return StopAsync();
    }

    private void Remove_Click(object sender, RoutedEventArgs args) => RemoveRequested?.Invoke(this, EventArgs.Empty);

    private async void Connect_Click(object sender, RoutedEventArgs args)
    {
        if (session != null) { await StopAsync(); return; }
        if (device.Id == localId()) { StatusText.Text = "该 ID 属于本机。"; return; }
        if (string.IsNullOrEmpty(Code.Password))
        { StatusText.Text = "请输入这台设备的连接码。"; Code.Focus(FocusState.Programmatic); return; }
        stopping = null;
        session = new ControllerSession(device.Id, Code.Password);
        Code.Password = "";
        Code.IsEnabled = false;
        ConnectButton.Content = "断开";
        StatusText.Text = "正在连接…";
        timer.Start();
    }

    private Task StopAsync(string message = "已断开。")
        => stopping ??= FinishStopAsync(message);

    private async Task FinishStopAsync(string message)
    {
        var current = session;
        if (current == null) return;
        ConnectButton.IsEnabled = false;
        timer.Stop();
        ReleaseInput();
        Viewport.IsEnabled = false;
        Viewport.Visibility = Visibility.Collapsed;
        Video.Source = bitmap = null;
        StatusText.Text = "正在结束会话…";
        current.Stop();
        await current.Completion;
        session = null;
        Code.IsEnabled = ConnectButton.IsEnabled = true;
        ConnectButton.Content = "连接";
        StatusText.Text = message;
    }

    private void RefreshFrame()
    {
        var current = session;
        if (current == null || stopping != null) return;
        int status = current.Status;
        if (status < 0)
        {
            _ = StopAsync(status switch {
                -2 => "对方拒绝了连接码，请重新输入。",
                -3 => "设备不存在或当前离线。",
                -4 => "连接超时，请检查网络和对方设备状态。",
                -5 => "对方已断开。",
                -6 => "无法验证信令服务器证书。",
                -7 => "主控组件无法加载，请检查安装目录。",
                -8 => "信令服务器不支持临时主控身份。",
                _ => "连接失败，请检查网络和对方设备状态。"
            });
            return;
        }
        using var frame = current.TakePicture();
        if (frame == null)
        {
            if (status == 1 && bitmap == null) StatusText.Text = "已建立会话，等待首帧…";
            return;
        }
        if (bitmap?.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
        {
            bitmap = new WriteableBitmap(frame.Width, frame.Height);
            Video.Source = bitmap;
        }
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(frame.Pixels, 0, checked(frame.Width * frame.Height * 4));
        bitmap.Invalidate();
        if (!Viewport.IsEnabled)
        {
            Viewport.IsEnabled = true;
            Viewport.Visibility = Visibility.Visible;
            StatusText.Text = "点击画面控制远端桌面。按 F8 将键盘焦点移回本地。";
        }
    }

    private bool Position(PointerRoutedEventArgs e, out float x, out float y)
    {
        x = y = 0;
        if (bitmap == null || (captured.HasValue && captured != e.Pointer.PointerId)) return false;
        double width = Viewport.ActualWidth, height = Viewport.ActualHeight;
        double scale = Math.Min(width / bitmap.PixelWidth, height / bitmap.PixelHeight);
        if (scale <= 0) return false;
        var p = e.GetCurrentPoint(Viewport).Position;
        double w = bitmap.PixelWidth * scale, h = bitmap.PixelHeight * scale;
        double nx = (p.X - (width - w) / 2) / w, ny = (p.Y - (height - h) / 2) / h;
        if (!captured.HasValue && (nx < 0 || nx > 1 || ny < 0 || ny > 1)) return false;
        x = (float)Math.Clamp(nx, 0, 1);
        y = (float)Math.Clamp(ny, 0, 1);
        return true;
    }

    private void PointerPressed_View(object sender, PointerRoutedEventArgs e) => ButtonChange(e);
    private void PointerReleased_View(object sender, PointerRoutedEventArgs e) => ButtonChange(e);
    private void PointerMoved_View(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(Viewport).Properties.PointerUpdateKind != PointerUpdateKind.Other)
        { ButtonChange(e); return; }
        if (Position(e, out var x, out var y)) session?.Pointer(x, y, 0);
    }
    private void ButtonChange(PointerRoutedEventArgs e)
    {
        if (!Position(e, out var x, out var y)) return;
        var p = e.GetCurrentPoint(Viewport).Properties;
        int flag = p.PointerUpdateKind switch {
            PointerUpdateKind.LeftButtonPressed => 1, PointerUpdateKind.LeftButtonReleased => 2,
            PointerUpdateKind.RightButtonPressed => 3, PointerUpdateKind.RightButtonReleased => 4,
            PointerUpdateKind.MiddleButtonPressed => 5, PointerUpdateKind.MiddleButtonReleased => 6,
            _ => 0
        };
        if (flag == 0) return;
        if ((flag & 1) != 0)
        {
            Viewport.Focus(FocusState.Pointer);
            if (!captured.HasValue && Viewport.CapturePointer(e.Pointer)) captured = e.Pointer.PointerId;
        }
        session?.Pointer(x, y, flag);
        if (!p.IsLeftButtonPressed && !p.IsRightButtonPressed && !p.IsMiddleButtonPressed && captured.HasValue)
        {
            captured = null;
            Viewport.ReleasePointerCapture(e.Pointer);
        }
        e.Handled = true;
    }
    private void Wheel_View(object sender, PointerRoutedEventArgs e)
    {
        if (!Position(e, out var x, out var y)) return;
        var p = e.GetCurrentPoint(Viewport).Properties;
        session?.Pointer(x, y, p.IsHorizontalMouseWheel ? 8 : 7, Math.Clamp(p.MouseWheelDelta, -1200, 1200));
        e.Handled = true;
    }
    private void KeyDown_View(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalKey == Windows.System.VirtualKey.F8)
        {
            ReleaseInput();
            ConnectButton.Focus(FocusState.Programmatic);
        }
        else session?.Key((int)e.OriginalKey, true);
        e.Handled = true;
    }
    private void KeyUp_View(object sender, KeyRoutedEventArgs e)
    { session?.Key((int)e.OriginalKey, false); e.Handled = true; }
    private void LostFocus_View(object sender, RoutedEventArgs e) => ReleaseInput();
    private void PointerLost_View(object sender, PointerRoutedEventArgs e)
    { if (captured == e.Pointer.PointerId) ReleaseInput(); }
    internal void ReleaseInput()
    {
        captured = null;
        Viewport.ReleasePointerCaptures();
        session?.Release();
    }
}
