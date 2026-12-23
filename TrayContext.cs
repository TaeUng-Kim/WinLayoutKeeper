using Microsoft.Win32;

namespace WinLayoutKeeper;

internal sealed class TrayContext : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppKey = @"Software\WinLayoutKeeper";
    private const string AppName = "WinLayoutKeeper";

    // 모니터 구성이 바뀐 뒤 이 시간 동안은 저장하지 않는다 (Windows가 창을 옮기는 중일 수 있음).
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RollBackWindow = TimeSpan.FromSeconds(5);
    // 새 창이 뜬 뒤 프로그램이 스스로 자리 잡을 시간을 준 다음 옮긴다.
    private static readonly TimeSpan NewWindowDelay = TimeSpan.FromSeconds(1.5);
    // 새 창을 재부팅 전 자리로 보내는 기능은 프로그램 시작 후 이 시간 동안만 동작한다.
    private static readonly TimeSpan StartupPlacementPeriod = TimeSpan.FromMinutes(10);
    private readonly DateTime _startTime = DateTime.Now;

    /// <summary>exe가 있는 폴더 (예전 버전은 여기에 파일을 만들었다).</summary>
    public static readonly string BaseDir = AppContext.BaseDirectory;
    /// <summary>배치·로그 저장 폴더: %LOCALAPPDATA%\WinLayoutKeeper. exe 폴더에는 아무것도 만들지 않는다.</summary>
    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
    private static readonly string LogPath = Path.Combine(DataDir, "WinLayoutKeeper.log");
    private const string ReleasesUrl = "https://github.com/TaeUng-Kim/WinLayoutKeeper/releases/latest";
    public static readonly string Version =typeof(TrayContext).Assembly.GetName().Version?.ToString(3) ?? "?";
    private static readonly string[] DataFiles = { "layouts.bin", "layouts.bin.tmp", "layouts.bin.bak", "layouts.bin.bad", "WinLayoutKeeper.log" };

    private readonly LayoutManager _layout;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _tickTimer;
    private readonly System.Windows.Forms.Timer _restoreTimer;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _pauseItem;

    private readonly HashSet<IntPtr> _knownWindows = new();
    private readonly Dictionary<IntPtr, DateTime> _pendingNew = new();
    private DateTime _lastDisplayChange = DateTime.MinValue;
    private DateTime _lastConfigChange = DateTime.MinValue;
    private Dictionary<IntPtr, Native.RECT>? _restoreBaseline; // 모니터 구성이 실제로 바뀐 마지막 시각
    private int _restoreAttempt;
    private DateTime _sessionEndingUntil = DateTime.MinValue;
    private string _currentSignature;

    public TrayContext()
    {
        Directory.CreateDirectory(DataDir);
        MigrateFromExeFolder();
        _layout = new LayoutManager(Path.Combine(DataDir, "layouts.bin")) { Log = WriteLog };
        _layout.LoadFromFile();
        (_currentSignature, int startCount) = LayoutManager.GetMonitorSignature();
        WriteLog($"시작 (v{Version}). 모니터 구성: {_currentSignature}");
        if (DisplayInfo.HasExternalMonitor(startCount)) _layout.TryAdoptLayout(_currentSignature);

        _statusItem = new ToolStripMenuItem("상태: 시작 중") { Enabled = false };
        _pauseItem = new ToolStripMenuItem("자동 저장 일시 중지");
        _pauseItem.Click += (_, _) => _pauseItem.Checked = !_pauseItem.Checked;
        _autoStartItem = new ToolStripMenuItem("Windows 로그인 시 자동 실행");
        _autoStartItem.Click += (_, _) => ToggleAutoStart();

        var menu = new ContextMenuStrip();
        // 맨 위: 프로그램 이름과 버전 (누르면 GitHub 릴리스 페이지에서 최신 버전 확인)
        var versionItem = new ToolStripMenuItem($"{AppName} v{Version}")
        {
            ToolTipText = "눌러서 GitHub에서 최신 버전 확인",
        };
        versionItem.Font = new Font(versionItem.Font, FontStyle.Bold);
        versionItem.Click += (_, _) => System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(ReleasesUrl) { UseShellExecute = true });
        menu.Items.Add(versionItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("지금 배치 저장", null, (_, _) => SaveNow());
        menu.Items.Add("지금 배치 복원", null, (_, _) => RestoreNow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add("저장 폴더 열기", null, (_, _) => System.Diagnostics.Process.Start("explorer.exe", DataDir));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("제거 (설정·배치 파일 삭제 후 종료)", null, (_, _) => UninstallFromMenu());
        menu.Items.Add("종료", null, (_, _) => ExitApp());
        menu.Opening += (_, _) => UpdateStatus();

        _tray = new NotifyIcon
        {
            Icon = IconArt.CreateTrayIcon(),
            Text = AppName,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => RestoreNow();

        EnsureFirstRunAutoStart();
        _autoStartItem.Checked = IsAutoStartEnabled();
        InstanceGuard.WriteRunning();

        _tickTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _tickTimer.Tick += (_, _) => Tick();
        _tickTimer.Start();

        _restoreTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _restoreTimer.Tick += (_, _) => DelayedRestore();

        // SystemEvents는 구독할 때의 스레드로 이벤트를 보내 준다. 컨트롤을 만들기 전에 구독하면
        // 다른 스레드에서 실행되어 1초 주기 저장과 겹칠 수 있으므로, 반드시 메뉴·타이머를 만든 뒤에 구독한다.
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        UpdateStatus();
    }

    /// <summary>로그오프·종료 때 마지막 배치를 파일에 남긴다.</summary>
    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        _layout.Flush();
        // 이후 창들이 하나씩 닫히는 모습이 저장되지 않게 한다. 종료가 취소되면 1분 뒤 다시 저장한다.
        _sessionEndingUntil = DateTime.Now.AddMinutes(1);
    }

    // ── 모니터 변경 처리 ─────────────────────────────

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        var (liveSig, _) = LayoutManager.GetMonitorSignature();
        WriteLog($"모니터 구성 변경 감지: {_currentSignature} -> {liveSig}, 마지막 배치 저장 {_layout.LastSnapshotTime:HH:mm:ss.fff}");
        // 모니터를 빼는 순간 Windows가 옮긴 창 위치가 저장됐을 수 있어 직전 몇 초 저장분은 버린다.
        if (liveSig != _currentSignature)
        {
            _layout.RollBack(_currentSignature, RollBackWindow);
            _lastConfigChange = DateTime.Now;
        }
        // 구성이 바뀌기 직전까지 메모리에 저장된 배치를 파일에도 남긴다.
        _layout.Flush();
        _lastDisplayChange = DateTime.Now;
        _restoreAttempt = 0;
        _restoreTimer.Stop();
        // 모니터는 한 대씩 빠지거나 붙어서 변경이 2~3초 간격으로 이어진다. 중간 구성에서 복원하지 않도록
        // 마지막 변경 뒤 4초 동안 더 바뀌지 않을 때 복원한다.
        _restoreTimer.Interval = 4000;
        _restoreTimer.Start(); // 연결 직후엔 모니터가 아직 준비되지 않았을 수 있어 잠시 기다린다.
    }

    private void DelayedRestore()
    {
        _restoreTimer.Stop();
        var (sig, count) = LayoutManager.GetMonitorSignature();
        _currentSignature = sig;
        _lastDisplayChange = DateTime.Now;

        bool external = DisplayInfo.HasExternalMonitor(count);
        if (external) _layout.TryAdoptLayout(sig);
        if (external && _layout.HasLayout(sig))
        {
            // 2회차는 1회차 직후 사용자가 직접 옮긴 창(지금 잡고 있는 창)을 건드리지 않는다.
            int n = _layout.Restore(sig, _restoreAttempt == 0 ? null : _restoreBaseline);
            _restoreBaseline = LayoutManager.CurrentRects();
            WriteLog($"자동 복원 {_restoreAttempt + 1}회차: 창 {n}개 이동 ({sig})");
            if (_restoreAttempt == 0)
                _tray.ShowBalloonTip(2000, AppName, $"모니터 배치를 복원했습니다 (창 {n}개).", ToolTipIcon.Info);
            // 늦게 자리 잡는 창이 있어 한 번 더 복원한다.
            if (++_restoreAttempt < 2) { _restoreTimer.Interval = 2500; _restoreTimer.Start(); }
        }
        // 복원이 끝난 시점의 창들은 이미 처리한 것으로 본다.
        _knownWindows.Clear();
        foreach (var h in LayoutManager.GetAppWindows()) _knownWindows.Add(h);
        _pendingNew.Clear();
        UpdateStatus();
    }

    /// <summary>1초마다: 새 창 자리 잡아 주기 + 배치 저장.</summary>
    private readonly EventWaitHandle _quitSignal = InstanceGuard.CreateQuitSignal();

    private void Tick()
    {
        // 새 버전이 교체를 요청하면 배치를 파일에 남기고 종료한다.
        if (_quitSignal.WaitOne(0))
        {
            WriteLog("새 버전의 교체 요청으로 종료");
            ExitApp();
            return;
        }
        if (_pauseItem.Checked || _restoreTimer.Enabled) return;
        if (DateTime.Now < _sessionEndingUntil) return;
        if (DateTime.Now - _lastDisplayChange < SettleTime) return;

        var (sig, count) = LayoutManager.GetMonitorSignature();
        if (sig != _currentSignature)
        {
            OnDisplayChanged(this, EventArgs.Empty); // 이벤트보다 먼저 변경을 감지한 경우
            return;
        }
        // 노트북 내장 화면만 켜져 있으면 아무것도 저장/이동하지 않는다.
        // 외부 모니터가 1대라도 있으면(덮개를 닫고 외부 모니터 1대만 쓰는 경우 포함) 저장한다.
        if (!DisplayInfo.HasExternalMonitor(count)) return;

        _layout.RetryNotResponding();

        // 새로 뜬 창을 재부팅 전 자리로 보낸다. 프로그램 시작(=보통 로그인) 직후 일정 시간 동안만 한다.
        // 평소 업무 중에 새로 여는 창(메일 창, 캡처 결과창 등)은 건드리지 않는다.
        var windows = LayoutManager.GetAppWindows();
        var now = DateTime.Now;
        bool placingAllowed = now - _startTime < StartupPlacementPeriod;
        foreach (var h in windows)
        {
            if (_knownWindows.Contains(h)) continue;
            // 숨겨져 있던 창이 모니터 구성이 바뀐 뒤 다시 나타나면 시간 제한 없이 원래 자리로 보낸다.
            bool reshown = _layout.IsReshownWindow(sig, h, _lastConfigChange);
            if (!placingAllowed && !reshown) { _knownWindows.Add(h); continue; }
            if (!_pendingNew.TryGetValue(h, out var first)) { _pendingNew[h] = now; continue; }
            if (now - first < NewWindowDelay) continue;
            if (reshown)
            {
                if (_layout.PlaceReshownWindow(sig, h, _lastConfigChange)) WriteLog($"다시 나타난 창 배치: {Native.GetTitle(h)}");
            }
            else if (_layout.PlaceNewWindow(sig, h)) WriteLog($"새 창 배치: {Native.GetTitle(h)}");
            _pendingNew.Remove(h);
            _knownWindows.Add(h);
        }
        var live = new HashSet<IntPtr>(windows);
        _knownWindows.RemoveWhere(h => !live.Contains(h));
        foreach (var h in _pendingNew.Keys.Where(h => !live.Contains(h)).ToList()) _pendingNew.Remove(h);

        // 자리 잡기 대기 중인 창이 있으면 그 창의 임시 위치가 저장되지 않도록 이번 저장은 건너뛴다.
        if (_pendingNew.Count == 0) _layout.Snapshot(sig);
    }

    // ── 수동 동작 ────────────────────────────────

    private void SaveNow()
    {
        var (sig, count) = LayoutManager.GetMonitorSignature();
        _currentSignature = sig;
        int n = _layout.Snapshot(sig);
        _tray.ShowBalloonTip(2000, AppName, $"현재 배치를 저장했습니다 (모니터 {count}대, 창 {n}개).", ToolTipIcon.Info);
        UpdateStatus();
    }

    private void RestoreNow()
    {
        var (sig, count) = LayoutManager.GetMonitorSignature();
        if (DisplayInfo.HasExternalMonitor(count)) _layout.TryAdoptLayout(sig);
        if (!_layout.HasLayout(sig))
        {
            _tray.ShowBalloonTip(2000, AppName, "현재 모니터 구성으로 저장된 배치가 없습니다.", ToolTipIcon.Info);
            return;
        }
        int n = _layout.Restore(sig);
        WriteLog($"수동 복원: 창 {n}개 이동");
        _tray.ShowBalloonTip(2000, AppName, n == 0 ? "이미 저장된 배치와 같습니다." : $"배치를 복원했습니다 (창 {n}개).", ToolTipIcon.Info);
    }

    private void UpdateStatus()
    {
        var (_, count) = LayoutManager.GetMonitorSignature();
        string time = _layout.LastSnapshotTime?.ToString("HH:mm:ss") ?? "없음";
        _statusItem.Text = $"모니터 {count}대 · 마지막 저장 {time}";
        string tip = $"{AppName} v{Version} - 모니터 {count}대";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    // ── 자동 실행 ────────────────────────────────

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(AppName) is string;
    }

    private static void SetAutoStart(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enable) key.SetValue(AppName, $"\"{Application.ExecutablePath}\"");
        else key.DeleteValue(AppName, false);
    }

    private void ToggleAutoStart()
    {
        SetAutoStart(!IsAutoStartEnabled());
        _autoStartItem.Checked = IsAutoStartEnabled();
    }

    /// <summary>처음 실행할 때 한 번만 자동 실행을 등록한다. 이후엔 사용자가 메뉴에서 끈 설정을 존중한다.</summary>
    private static void EnsureFirstRunAutoStart()
    {
        using var key = Registry.CurrentUser.CreateSubKey(AppKey);
        if (key.GetValue("Initialized") is null)
        {
            SetAutoStart(true);
            key.SetValue("Initialized", 1);
        }
        else if (IsAutoStartEnabled())
        {
            SetAutoStart(true); // exe 위치가 바뀌었을 수 있으니 경로를 갱신한다.
        }
    }

    // ── 제거 ─────────────────────────────────────

    private void UninstallFromMenu()
    {
        var answer = MessageBox.Show(
            "WinLayoutKeeper를 제거합니다.\n\n" +
            "· Windows 로그인 시 자동 실행 등록 삭제\n" +
            "· 프로그램 설정(레지스트리) 삭제\n" +
            $"· 저장된 창 배치(layouts.bin)와 로그 파일 삭제\n   ({DataDir})\n\n" +
            "저장된 배치는 복구할 수 없습니다. 계속할까요?",
            "WinLayoutKeeper 제거", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        // 지운 파일이 다시 만들어지지 않도록 저장부터 멈춘다.
        _tickTimer.Stop();
        _restoreTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;

        var failed = Uninstall();
        if (failed.Count == 0)
        {
            MessageBox.Show(
                "설정과 배치 파일을 모두 삭제했습니다.\n\n" +
                "실행 중인 프로그램은 스스로를 지울 수 없어서, 확인을 누르면 exe가 있는 폴더를 열어 드립니다.\n" +
                "WinLayoutKeeper.exe를 삭제하면 제거가 끝납니다.",
                "WinLayoutKeeper 제거", MessageBoxButtons.OK, MessageBoxIcon.Information);
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{Application.ExecutablePath}\"");
        }
        else
        {
            MessageBox.Show("일부 항목을 삭제하지 못했습니다:\n\n" + string.Join("\n", failed),
                "WinLayoutKeeper 제거", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        _uninstalled = true;
        ExitApp();
    }

    /// <summary>자동 실행·레지스트리·배치·로그를 삭제한다. 실패한 항목 목록을 반환.</summary>
    public static List<string> Uninstall()
    {
        var failed = new List<string>();
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            // 다른 위치의 exe를 가리키는 등록이어도 같은 이름이면 지운다.
            run?.DeleteValue(AppName, false);
        }
        catch (Exception ex) { failed.Add($"자동 실행 등록: {ex.Message}"); }

        try { Registry.CurrentUser.DeleteSubKeyTree(AppKey, false); }
        catch (Exception ex) { failed.Add($"레지스트리 설정: {ex.Message}"); }

        // 저장 폴더와, 예전 버전이 exe 옆에 남긴 파일까지 지운다.
        foreach (var dir in new[] { DataDir, BaseDir })
            foreach (var name in DataFiles)
            {
                string path = Path.Combine(dir, name);
                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception ex) { failed.Add($"{path}: {ex.Message}"); }
            }
        try { if (Directory.Exists(DataDir) && !Directory.EnumerateFileSystemEntries(DataDir).Any()) Directory.Delete(DataDir); }
        catch (Exception ex) { failed.Add($"{DataDir}: {ex.Message}"); }
        return failed;
    }

    /// <summary>예전 버전이 exe 옆에 만든 파일을 저장 폴더로 옮긴다 (배치는 이어서 쓰고, 로그는 지운다).</summary>
    private static void MigrateFromExeFolder()
    {
        if (string.Equals(Path.GetFullPath(BaseDir).TrimEnd('\\'), Path.GetFullPath(DataDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            string oldBin = Path.Combine(BaseDir, "layouts.bin"), newBin = Path.Combine(DataDir, "layouts.bin");
            if (File.Exists(oldBin))
            {
                if (!File.Exists(newBin)) File.Move(oldBin, newBin);
                else File.Delete(oldBin);
                WriteLog($"예전 위치의 배치 파일을 옮김: {oldBin}");
            }
            foreach (var name in new[] { "layouts.bin.tmp", "WinLayoutKeeper.log" })
            {
                string p = Path.Combine(BaseDir, name);
                if (File.Exists(p)) File.Delete(p);
            }
        }
        catch (Exception ex) { WriteLog($"예전 파일 옮기기 실패: {ex.Message}"); }
    }

    // ── 로그 ─────────────────────────────────────

    private static bool _uninstalled;

    public static void WriteLog(string msg)
    {
        if (_uninstalled) return; // 제거 후엔 로그 파일을 다시 만들지 않는다.
        try
        {
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 1_000_000) fi.Delete();
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
        }
        catch { /* 로그 실패는 무시 */ }
    }

    private void ExitApp()
    {
        WriteLog("종료");
        if (!_uninstalled) _layout.Flush();
        InstanceGuard.ClearRunning();
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        _tickTimer.Stop();
        _restoreTimer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }
}
