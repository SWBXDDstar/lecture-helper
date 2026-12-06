using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using LectureHelper.Native;
using LectureHelper.Services;
using ScreenCapture.Services;
using ScreenCapture.Views;
using Forms = System.Windows.Forms;

namespace ScreenCapture;

public partial class App : Application
{
    private const uint VK_S = 0x53;
    private const uint VK_F1 = 0x70;
    private const uint VK_F2 = 0x71;
    private const uint VK_F3 = 0x72;

    private const string StartupName = "ScreenCapture";

    private static Mutex? _instanceMutex;

    private HotkeyService? _hotkeys;
    private Forms::NotifyIcon? _tray;
    private CaptureWindow? _capture;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(true, "LectureHelper.ScreenCapture.SingleInstance", out bool isOwner);
        if (!isOwner)
        {
            MessageBox.Show("ScreenCapture가 이미 실행 중입니다. 작업 표시줄 오른쪽 트레이를 확인하세요.",
                "ScreenCapture", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log("UNHANDLED: " + args.Exception);
            MessageBox.Show($"오류가 발생했습니다.\n\n{args.Exception.Message}\n\n로그: {LogPath}",
                "ScreenCapture", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        StartupRegistration.RefreshIfMoved(StartupName);
        SetupTray();
        SetupHotkeys();
    }

    /// <summary>
    /// Tray balloon used to confirm a silent save. Static so the capture overlay can report after
    /// it has already closed itself.
    /// </summary>
    internal static void Notify(string title, string message, bool warning = false)
    {
        if (Current is App app && app._tray is { } tray)
            tray.ShowBalloonTip(4000, title, message,
                warning ? Forms::ToolTipIcon.Warning : Forms::ToolTipIcon.Info);
    }

    internal static string LogPath => Path.Combine(Path.GetTempPath(), "ScreenCapture.log");

    internal static void Log(string message)
    {
        try
        {
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    private void SetupTray()
    {
        var menu = new Forms::ContextMenuStrip();
        menu.Items.Add("화면 캡처  (Ctrl+F1)", null, (_, _) => StartCapture());
        menu.Items.Add("글자 읽어 복사  (Ctrl+F2)", null, (_, _) => StartCapture(textMode: true));
        menu.Items.Add("클립보드 이미지 고정  (F3)", null, (_, _) => PinFromClipboard());
        menu.Items.Add(new Forms::ToolStripSeparator());
        menu.Items.Add(LectureHelper.Views.MonitorMenuItem.Create(
            "캡처 화면",
            () => AppSettings.CaptureMonitor,
            v => AppSettings.CaptureMonitor = v));
        menu.Items.Add(BuildSaveFolderItem());
        menu.Items.Add(LectureHelper.Views.StartupMenuItem.Create(StartupName));
        menu.Items.Add("단축키 안내", null, (_, _) => ShowHelp());
        menu.Items.Add("종료", null, (_, _) => Shutdown());

        _tray = new Forms::NotifyIcon
        {
            Icon = BuildTrayIcon(),
            Text = "ScreenCapture — 캡처 · 모자이크 · 화면 고정",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms::MouseButtons.Left) StartCapture();
        };
    }

    /// <summary>Shows the current folder in the label so it can be checked without opening anything.</summary>
    private static Forms::ToolStripMenuItem BuildSaveFolderItem()
    {
        var item = new Forms::ToolStripMenuItem { Text = SaveFolderLabel() };

        item.Click += (_, _) =>
        {
            using var picker = new Forms::FolderBrowserDialog
            {
                Description = "캡처를 저장할 폴더를 고르세요.",
                UseDescriptionForTitle = true,
                SelectedPath = AppSettings.SaveFolder,
                ShowNewFolderButton = true,
            };

            if (picker.ShowDialog() != Forms::DialogResult.OK) return;

            AppSettings.SaveFolder = picker.SelectedPath;
            item.Text = SaveFolderLabel();
            Notify("저장 폴더를 바꿨습니다", picker.SelectedPath);
        };

        return item;
    }

    private static string SaveFolderLabel()
    {
        string folder = AppSettings.SaveFolder;
        string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
        return $"저장 폴더:  {(name.Length > 0 ? name : folder)}…";
    }

    private void SetupHotkeys()
    {
        _hotkeys = new HotkeyService();

        // Ctrl+F1 rather than bare F1: grabbing F1 system-wide would keep it from reaching the
        // overlays, which would push the shortcut hint onto F2 - a key that must stay free.
        bool ctrlF1 = _hotkeys.Register(NativeMethods.MOD_CONTROL, VK_F1, StartCapture);
        _hotkeys.Register(NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, VK_S, StartCapture);
        // Ctrl+F2: 영역을 고르면 그 안의 글자를 읽어 클립보드에 복사한다. 오버레이 안에서는 Ctrl+F2 를 쓰지 않는다.
        _hotkeys.Register(NativeMethods.MOD_CONTROL, VK_F2, () => StartCapture(textMode: true));
        _hotkeys.Register(0, VK_F3, PinFromClipboard);

        _tray?.ShowBalloonTip(3000, "ScreenCapture 실행 중",
            ctrlF1
                ? "Ctrl+F1 로 캡처를 시작하세요."
                : "Ctrl+F1 을 다른 프로그램이 쓰고 있습니다. Ctrl+Shift+S 를 쓰세요.",
            Forms::ToolTipIcon.Info);
    }

    private void StartCapture() => StartCapture(textMode: false);

    private void StartCapture(bool textMode)
    {
        if (_capture is not null) return;

        try
        {
            _capture = new CaptureWindow(textMode);
            _capture.Closed += (_, _) =>
            {
                _capture = null;
                ReleaseMemory();
            };
            _capture.Show();
            _capture.Activate();
        }
        catch (Exception ex)
        {
            _capture = null;
            MessageBox.Show($"캡처를 시작하지 못했습니다.\n\n{ex.Message}", "ScreenCapture",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 캡처는 화면 전체를 복사해 쥐고 있다 (모니터가 여럿이면 수십 MB). 닫아도 .NET은 그걸 바로 치우지 않아서
    /// 쓸 때마다 늘어났다 (26.12.06 실측: 켠 직후 120MB → 몇 번 쓰고 400MB). 닫은 뒤 한 번 치운다.
    /// 지연을 두는 건 창이 완전히 사라진 뒤에 치워야 그 창이 쥔 것까지 같이 나가기 때문이다.
    /// </summary>
    internal static async void ReleaseMemory()
    {
        await System.Threading.Tasks.Task.Delay(800);

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        // 치운 자리를 윈도우에 돌려줘야 작업 관리자의 숫자도 같이 내려간다.
        NativeMethods.SetProcessWorkingSetSize(
            System.Diagnostics.Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
    }

    /// <summary>고른 영역의 글자를 읽어 클립보드에 넣고, 몇 글자를 복사했는지 풍선으로 알린다.</summary>
    internal static async void ReadText(BitmapSource image)
    {
        try
        {
            string text = await OcrReader.ReadAsync(image);

            if (text.Length == 0)
            {
                Notify("글자를 찾지 못했습니다", "영역을 조금 넓게 잡거나 글자가 선명한 곳을 골라 보세요.", warning: true);
                return;
            }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetText(text, TextDataFormat.UnicodeText);
                    break;
                }
                catch (System.Runtime.InteropServices.COMException) when (attempt < 4)
                {
                    await System.Threading.Tasks.Task.Delay(60);
                }
            }

            string preview = text.Replace("\r\n", " ").Replace('\n', ' ');
            if (preview.Length > 60) preview = preview[..60] + "…";
            Notify($"글자 {text.Length}자를 복사했습니다", preview);
        }
        catch (Exception ex)
        {
            Log("OCR: " + ex);
            Notify("글자를 읽지 못했습니다", ex.Message, warning: true);
        }
        finally
        {
            // 창이 닫힌 뒤에도 읽는 동안 그림을 쥐고 있었으므로, 다 읽고 나서 한 번 더 치운다.
            ReleaseMemory();
        }
    }

    private void PinFromClipboard()
    {
        BitmapSource? image = null;
        try
        {
            if (Clipboard.ContainsImage()) image = Clipboard.GetImage();
        }
        catch
        {
            // Clipboard access can transiently fail while another app holds it.
        }

        if (image is null)
        {
            _tray?.ShowBalloonTip(2000, "ScreenCapture", "클립보드에 이미지가 없습니다.", Forms::ToolTipIcon.Warning);
            return;
        }

        PinWindow.Pin(image, null);
    }

    private static void ShowHelp()
    {
        MessageBox.Show(
            """
            [전역 단축키]
              Ctrl+F1  또는  Ctrl+Shift+S   화면 캡처 시작
              Ctrl+F2                        영역을 드래그하면 그 안의 글자를 읽어 복사
              F3                             클립보드 이미지를 화면에 고정

            [영역 선택]
              드래그            영역 선택 (드래그 없이 클릭하면 창 전체 선택)
              Alt+드래그        선택 영역 이동
              테두리 핸들       선택 영역 크기 조절
              Ctrl+A            화면 전체 선택
              C                 커서 위치의 색상 코드 복사

            [그리기 — ScreenNote와 동일한 단축키]
              드래그            펜
              Ctrl+드래그       네모
              Tab+드래그        동그라미
              Shift+드래그      직선
              Ctrl+Shift+드래그 화살표
              마우스 휠         선 두께
              R G B Y P O       색상 (빨강 초록 파랑 노랑 분홍 주황)
              T                 텍스트
              E                 전체 지우기
              Ctrl+Z / Ctrl+Y   실행 취소 / 다시 실행
              F1                단축키 안내 보기

            [도구 — 같은 키를 다시 누르면 해제]
              H                 형광펜
              M                 모자이크        Shift+M  흐리게
              N                 숫자 마커       클릭할 때마다 1, 2, 3...

            [마무리]
              Ctrl+C 또는 Enter 복사하고 닫기
              Ctrl+S            저장 폴더에 바로 저장 (대화상자 없음)
              Ctrl+Alt+S        다른 위치를 골라 저장
              Ctrl+D            선택 영역을 화면에 고정
              Esc  또는  X      취소 (도구 해제 → 선택 해제 → 나가기)

            저장 폴더는 기본이 [다운로드] 이고, 트레이 메뉴에서 바꿀 수 있습니다.
            어디에 저장됐는지는 저장 직후 알림으로 알려줍니다.

            [고정된 이미지에서]
              드래그            이동
              휠                확대 / 축소
              Ctrl+휠           투명도 조절
              마우스 오른쪽     메뉴 (복사 / 저장 / 원본 크기 / 닫기)
              Esc               닫기
            """,
            "ScreenCapture 단축키", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static Icon BuildTrayIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var background = new SolidBrush(System.Drawing.Color.FromArgb(255, 43, 47, 54));
            g.FillEllipse(background, 0, 0, 31, 31);

            using var frame = new Pen(System.Drawing.Color.FromArgb(255, 120, 190, 255), 2.4f);
            g.DrawRectangle(frame, 8, 10, 16, 12);
            using var accent = new SolidBrush(System.Drawing.Color.FromArgb(255, 240, 70, 70));
            g.FillRectangle(accent, 12, 14, 8, 4);
        }

        IntPtr handle = bitmap.GetHicon();
        return (Icon)Icon.FromHandle(handle).Clone();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeys?.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
