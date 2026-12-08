using Microsoft.Win32;

namespace WinLayoutKeeper;

/// <summary>
/// 중복 실행 처리. 이미 실행 중인 프로그램과 버전을 비교해서,
/// 더 새로운 버전이 나중에 실행되면 사용자 확인 후 예전 버전을 종료하고 교체한다.
/// </summary>
internal static class InstanceGuard
{
    private const string MutexName = @"Local\WinLayoutKeeper_SingleInstance"; // v0.1.0부터 같은 이름
    private const string QuitEventName = @"Local\WinLayoutKeeper_Quit";
    private const string AppKey = @"Software\WinLayoutKeeper";
    private const string Title = "WinLayoutKeeper";

    public static Version MyVersion => typeof(InstanceGuard).Assembly.GetName().Version ?? new Version(0, 0);
    private static string V(Version v) => v.ToString(3);

    /// <summary>
    /// 이 프로세스가 실행 권한을 얻으면 mutex를, 실행하지 말아야 하면 null을 돌려준다.
    /// replaceWithoutAsking: 더 새로운 버전일 때 묻지 않고 교체 (--replace)
    /// </summary>
    public static Mutex? Acquire(bool replaceWithoutAsking)
    {
        var mutex = new Mutex(true, MutexName, out bool isNew);
        if (isNew) return mutex;

        var (runVer, runPath) = ReadRunning();
        var mine = MyVersion;

        if (runVer is null)
        {
            // v1.1.0 이하는 실행 중 버전을 기록하지 않고 종료 신호도 받지 못한다.
            Show("이미 실행 중인 WinLayoutKeeper가 있습니다 (이전 버전일 수 있음).\n\n" +
                 $"이 파일(v{V(mine)})로 바꾸려면 트레이 아이콘 우클릭 → 종료 후 다시 실행해 주세요.", MessageBoxIcon.Information);
            mutex.Dispose();
            return null;
        }

        if (mine <= runVer)
        {
            string msg = mine == runVer
                ? $"WinLayoutKeeper v{V(runVer)}이(가) 이미 실행 중입니다."
                : $"더 새로운 WinLayoutKeeper v{V(runVer)}이(가) 이미 실행 중입니다.\n\n" +
                  $"이 파일은 예전 버전(v{V(mine)})이라 실행하지 않습니다. 지워도 됩니다.";
            Show(msg + (runPath is null ? "" : $"\n\n실행 중인 파일: {runPath}"), MessageBoxIcon.Information);
            mutex.Dispose();
            return null;
        }

        // 나중에 실행한 쪽이 더 새로운 버전
        if (!replaceWithoutAsking)
        {
            var answer = MessageBox.Show(
                $"WinLayoutKeeper v{V(runVer)}이(가) 실행 중입니다.\n" +
                $"이 파일은 더 새로운 버전(v{V(mine)})입니다.\n\n" +
                "실행 중인 프로그램을 종료하고 새 버전으로 바꿀까요?\n" +
                "저장된 창 배치와 자동 실행 설정은 그대로 이어집니다.",
                Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) { mutex.Dispose(); return null; }
        }

        try
        {
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
            quit.Set();
            bool acquired;
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { acquired = true; } // 예전 프로세스가 종료되며 넘겨준 경우
            if (acquired) return mutex;
        }
        catch { /* 아래 안내로 */ }

        Show("실행 중인 프로그램이 종료되지 않았습니다.\n트레이 아이콘 우클릭 → 종료 후 다시 실행해 주세요.", MessageBoxIcon.Warning);
        mutex.Dispose();
        return null;
    }

    private static void Show(string msg, MessageBoxIcon icon) =>
        MessageBox.Show(msg, Title, MessageBoxButtons.OK, icon);

    // ── 실행 중인 프로그램이 쓰는 부분 ─────────────────────

    /// <summary>실행 중 버전과 경로를 기록한다 (다음에 실행되는 프로그램이 비교용으로 읽음).</summary>
    public static void WriteRunning()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKey);
            key.SetValue("RunningVersion", V(MyVersion));
            key.SetValue("RunningPath", Application.ExecutablePath);
        }
        catch { }
    }

    public static void ClearRunning()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKey, writable: true);
            key?.DeleteValue("RunningVersion", false);
            key?.DeleteValue("RunningPath", false);
        }
        catch { }
    }

    private static (Version? ver, string? path) ReadRunning()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKey);
            var ver = key?.GetValue("RunningVersion") is string s && Version.TryParse(s, out var v) ? v : null;
            return (ver, key?.GetValue("RunningPath") as string);
        }
        catch { return (null, null); }
    }

    /// <summary>새 버전이 보낸 종료 신호를 받는 핸들.</summary>
    public static EventWaitHandle CreateQuitSignal() =>
        new(false, EventResetMode.AutoReset, QuitEventName);
}
