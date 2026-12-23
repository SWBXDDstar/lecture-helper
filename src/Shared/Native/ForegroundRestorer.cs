using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;

namespace LectureHelper.Native;

/// <summary>
/// 전체 화면 오버레이가 닫힌 뒤 화면을 열기 전 모습으로 돌려놓는다. 두 가지를 한다.
/// 1) 원래 앞에 있던 창에 포커스를 돌려준다. 안 하면 윈도우가 갈 곳을 못 찾아 바탕화면이 나온다.
/// 2) 오버레이 때문에 최소화된 창을 다시 편다. 오버레이는 정지 사진이라 뒤에서 창이 내려가도
///    닫을 때까지 안 보인다. 그래서 열 때 펴져 있던 창을 적어 두고, 내려가는 즉시 가려진 채로 다시 편다.
///    닫을 때까지 미루면 창이 닫혔다 열리는 모습이 그대로 보인다 (26.12.22).
/// 열기 전부터 최소화돼 있던 창은 건드리지 않는다.
/// 오버레이를 만들 때 하나 만들고, 화면을 덮으면 <see cref="Watch"/> 를, 닫히기 시작할 때(아직 화면을 덮고 있을 때) <see cref="Restore"/> 를 부른다.
/// </summary>
public sealed class ForegroundRestorer
{
    /// <summary>닫은 뒤 지켜보는 시간. 길면 사장님이 직접 내린 창까지 다시 펴게 된다.</summary>
    private static readonly TimeSpan WatchAfterClose = TimeSpan.FromMilliseconds(800);

    private static ForegroundRestorer? _latest;

    private readonly record struct OpenWindow(IntPtr Handle, NativeMethods.RECT Bounds, bool Maximized);

    private readonly IntPtr _previous = NativeMethods.GetForegroundWindow();
    private readonly List<OpenWindow> _open = FindOpenWindows();
    private readonly HashSet<IntPtr> _logged = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly NativeMethods.WinEventProc _onMinimize;
    private NativeMethods.RECT _covered;
    private IntPtr _hook;
    private bool _closing;

    public ForegroundRestorer()
    {
        // 앞 오버레이의 뒷정리가 새 오버레이와 포커스를 다투지 않게 한다.
        _latest?.Stop();
        _latest = this;

        _onMinimize = (_, _, _, _, _, _, _) => OnTick();
        _watch.Tick += (_, _) => OnTick();
    }

    /// <summary>오버레이가 화면을 덮은 직후에 부른다. 이때부터 뒤에서 내려가는 창을 되돌린다.</summary>
    /// <param name="covered">오버레이가 덮은 영역(물리 픽셀).</param>
    public void Watch(NativeMethods.RECT covered)
    {
        _covered = covered;
        // 알림(hook)은 내려가는 즉시 알려 준다. 타이머는 알림을 놓쳤을 때를 위한 대비다.
        _hook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
            NativeMethods.EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _onMinimize, 0, 0, 0);
        _watch.Start();
    }

    private void Stop()
    {
        _watch.Stop();
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    public void Restore()
    {
        if (_closing) return;
        LogMinimized("열려 있는 동안");
        _closing = true;

        // 덮인 화면의 창은 사장님이 손으로 내릴 수 없으니 다시 편다.
        // 옆 모니터의 창은 직접 내렸을 수 있으니 그대로 두고, 닫은 뒤에도 지켜보지 않는다.
        Reopen(w => IsCenterInside(w.Bounds, _covered), NativeMethods.SW_RESTORE);
        _open.RemoveAll(w => NativeMethods.IsIconic(w.Handle) && !IsCenterInside(w.Bounds, _covered));
        FocusPrevious();

        _clock.Restart();
        _watch.Interval = TimeSpan.FromMilliseconds(40);
    }

    private void OnTick()
    {
        if (!_closing)
        {
            LogMinimized("열려 있는 동안");
            // 보통 창은 포커스를 뺏지 않고 편다.
            Reopen(w => !w.Maximized && IsCenterInside(w.Bounds, _covered), NativeMethods.SW_SHOWNOACTIVATE);
            // 최대화 창은 그렇게 펴면 최대화가 풀린다. SW_RESTORE 는 포커스를 잠깐 가져가므로
            // (오버레이가 곧 되찾는다) 긋던 선이 끊기지 않게 단추를 뗀 뒤에 편다. 타이머가 다시 부른다.
            if ((NativeMethods.GetAsyncKeyState(0x01) & 0x8000) == 0)
                Reopen(w => w.Maximized && IsCenterInside(w.Bounds, _covered), NativeMethods.SW_RESTORE);
            return;
        }

        LogMinimized("닫은 뒤");
        if (Reopen(_ => true, NativeMethods.SW_RESTORE)) FocusPrevious();
        if (_clock.Elapsed > WatchAfterClose) Stop();
    }

    private bool Reopen(Predicate<OpenWindow> wanted, int how)
    {
        bool any = false;
        // 목록은 앞 창부터다. 뒤 창부터 펴야 원래 겹친 순서가 된다.
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            var window = _open[i];
            if (!NativeMethods.IsWindow(window.Handle) || !NativeMethods.IsIconic(window.Handle)) continue;
            if (!wanted(window)) continue;

            // Async: 응답 없는 프로그램이 있어도 이쪽이 같이 멈추지 않는다. 최대화였던 창은 최대화로 돌아온다.
            NativeMethods.ShowWindowAsync(window.Handle, how);
            any = true;
        }
        return any;
    }

    private void FocusPrevious()
    {
        if (_previous == IntPtr.Zero || !NativeMethods.IsWindow(_previous)) return;
        // 다시 펴라고 한 창은 아직 최소화로 보일 수 있다. 열 때 펴져 있던 창이면 그대로 넘긴다.
        if (NativeMethods.IsIconic(_previous) && !_open.Exists(w => w.Handle == _previous)) return;

        NativeMethods.SetForegroundWindow(_previous);
    }

    private static bool IsCenterInside(NativeMethods.RECT window, NativeMethods.RECT area)
    {
        int x = window.Left + window.Width / 2;
        int y = window.Top + window.Height / 2;
        return x >= area.Left && x < area.Right && y >= area.Top && y < area.Bottom;
    }

    private static List<OpenWindow> FindOpenWindows()
    {
        var found = new List<OpenWindow>();
        NativeMethods.EnumWindows((handle, _) =>
        {
            if (NativeMethods.IsWindowVisible(handle) && !NativeMethods.IsIconic(handle)
                && NativeMethods.GetWindowRect(handle, out var bounds) && bounds.Width > 0 && bounds.Height > 0)
                found.Add(new OpenWindow(handle, bounds, NativeMethods.IsZoomed(handle)));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>원인을 아직 모르므로 언제·어느 프로그램이 내려갔는지 남긴다. 창 제목은 적지 않는다.</summary>
    private void LogMinimized(string phase)
    {
        foreach (var window in _open)
        {
            if (!NativeMethods.IsIconic(window.Handle) || !_logged.Add(window.Handle)) continue;

            try
            {
                string app = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "LectureHelper";
                File.AppendAllText(Path.Combine(Path.GetTempPath(), app + ".log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  최소화됨: {ProcessNameOf(window.Handle)}, " +
                    $"{phase} {_clock.ElapsedMilliseconds}ms, 맨 앞: {ProcessNameOf(NativeMethods.GetForegroundWindow())}, " +
                    $"원래 앞: {ProcessNameOf(_previous)}, 입력: {InputNow()}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>창이 내려간 순간 눌려 있던 보조키·단추와 입력 장치. 글자 키는 적지 않는다.</summary>
    private static string InputNow()
    {
        var held = new List<string>();
        foreach (var (key, name) in new[]
                 {
                     (0x5B, "Win"), (0x5C, "Win"), (0x11, "Ctrl"), (0x10, "Shift"), (0x12, "Alt"),
                     (0x01, "왼쪽 단추"), (0x02, "오른쪽 단추"), (0x04, "가운데 단추"),
                 })
            if ((NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0) held.Add(name);

        string device = Stylus.CurrentStylusDevice?.TabletDevice?.Type switch
        {
            TabletDeviceType.Stylus => "펜",
            TabletDeviceType.Touch => "터치",
            _ => "마우스·터치패드",
        };
        return $"{device} [{string.Join("+", held)}]";
    }

    private static string ProcessNameOf(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return "없음";
        NativeMethods.GetWindowThreadProcessId(handle, out uint id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "?";
        }
    }
}
