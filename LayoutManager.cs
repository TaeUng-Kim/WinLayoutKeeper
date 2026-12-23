using System.Runtime.InteropServices;
using static WinLayoutKeeper.Native;

namespace WinLayoutKeeper;

/// <summary>창 하나의 저장 정보.</summary>
internal sealed class WindowEntry
{
    public IntPtr Hwnd;                 // 현재 세션에서 연결된 창 (재부팅 후엔 Zero)
    public string ExePath = "";
    public string ClassName = "";
    public string Title = "";
    public int ShowCmd;                 // 1=보통, 2=최소화, 3=최대화
    public RECT Rect;                   // 실제 화면 위치 (스냅된 창도 정확함)
    public WINDOWPLACEMENT Placement;   // 최대화/최소화 창의 복원 위치용
    public DateTime LastSeen;
    public bool FromPreviousSession;    // 파일에서 불러온(재부팅 전) 기록인지
    public IntPtr LastHwnd;             // 숨겨지기 전에 연결돼 있던 창 (파일에는 저장하지 않음)

    public bool IsBound => Hwnd != IntPtr.Zero && IsWindow(Hwnd);
}

/// <summary>
/// 모니터 구성(서명)별로 창 배치를 보관하고, 같은 구성으로 돌아오면 복원한다.
/// 배치는 layouts.bin 파일에 저장되어 재부팅 후에도 남는다.
/// </summary>
internal sealed class LayoutManager
{
    private const uint FileMagic = 0x314B4C57; // "WLK1"
    private const int FileVersion = 1;
    private static readonly TimeSpan EntryExpiry = TimeSpan.FromDays(30);

    private readonly Dictionary<string, List<WindowEntry>> _layouts = new();
    private readonly string _filePath;
    private byte[]? _lastSaved;

    public DateTime? LastSnapshotTime { get; private set; }
    public Action<string>? Log;

    public LayoutManager(string filePath) { _filePath = filePath; }

    // ── 모니터 ───────────────────────────────────

    /// <summary>모니터 구성 서명. 장치명(DISPLAY번호)은 재연결 때 바뀌므로 위치/크기만 쓴다.</summary>
    public static (string signature, int count) GetMonitorSignature()
    {
        var parts = new List<string>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr d) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref info))
            {
                var m = info.rcMonitor;
                parts.Add($"{m.Left},{m.Top},{m.Width}x{m.Height}");
            }
            return true;
        }, IntPtr.Zero);
        parts.Sort(StringComparer.Ordinal);
        return (string.Join("|", parts), parts.Count);
    }

    public static List<IntPtr> GetAppWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;
            long ex = GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
            if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (string.IsNullOrEmpty(GetTitle(hWnd))) return true;
            list.Add(hWnd);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // 창 핸들별 실행 파일 경로 캐시. 프로세스 열기가 가장 비싼 작업이라 처음 한 번만 한다.
    // 핸들이 재사용될 수 있으므로 프로세스 ID가 같을 때만 캐시를 쓴다.
    private static readonly Dictionary<IntPtr, (uint pid, string path)> ExeCache = new();

    private static string ExePathOf(IntPtr hWnd)
    {
        GetWindowThreadProcessId(hWnd, out uint pid);
        if (ExeCache.TryGetValue(hWnd, out var c) && c.pid == pid) return c.path;
        string path = GetExePath(hWnd);
        ExeCache[hWnd] = (pid, path);
        return path;
    }

    private static void PruneExeCache(HashSet<IntPtr> live)
    {
        foreach (var h in ExeCache.Keys.Where(h => !live.Contains(h)).ToList()) ExeCache.Remove(h);
    }

    private static WindowEntry? Capture(IntPtr hWnd)
    {
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hWnd, ref wp) || !GetWindowRect(hWnd, out var rect)) return null;
        return new WindowEntry
        {
            Hwnd = hWnd,
            ExePath = ExePathOf(hWnd),
            ClassName = GetClass(hWnd),
            Title = GetTitle(hWnd),
            ShowCmd = IsIconic(hWnd) ? SW_SHOWMINIMIZED : IsZoomed(hWnd) ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL,
            Rect = rect,
            Placement = wp,
            LastSeen = DateTime.Now,
        };
    }

    // ── 저장 ─────────────────────────────────────

    /// <summary>
    /// 현재 열린 창의 배치를 저장한다. 지금 닫혀 있는 창의 기록은 남겨 두어
    /// 나중에(재부팅 후 포함) 같은 프로그램을 열면 그 자리로 보낼 수 있게 한다.
    /// </summary>
    public int Snapshot(string signature)
    {
        if (!_layouts.TryGetValue(signature, out var list))
            _layouts[signature] = list = new List<WindowEntry>();

        var windows = GetAppWindows();
        var live = new HashSet<IntPtr>(windows);
        PruneExeCache(live);
        int count = 0;

        // [진단] 창이 다른 모니터로 옮겨진 채 기록되는 순간을 로그로 남긴다.
        var mons = ParseSignature(signature);
        var prevMon = list.Where(e => e.Hwnd != IntPtr.Zero && live.Contains(e.Hwnd))
                          .GroupBy(e => e.Hwnd).ToDictionary(g => g.Key, g => MonitorIndexOf(mons, Basis(g.First())));

        // 살아 있는 창과 연결된 기록은 지우고 새로 만든다.
        // 응답이 없어 아직 못 옮긴 창은 지금 위치가 틀린 위치이므로, 기존 기록을 그대로 둔다.
        list.RemoveAll(e => e.Hwnd != IntPtr.Zero && live.Contains(e.Hwnd) && !_retry.ContainsKey(e.Hwnd));
        // 숨었다가 다시 나타난 창은 지금 상태로 새로 기록하므로, 숨기 전 기록은 버린다.
        // (남겨 두면 트레이로 숨을 때마다 쌓여서, 나타날 때마다 예전 자리로 보내게 된다)
        list.RemoveAll(e => e.Hwnd == IntPtr.Zero && e.LastHwnd != IntPtr.Zero && live.Contains(e.LastHwnd)
                            && e.ExePath == ExePathOf(e.LastHwnd) && e.ClassName == GetClass(e.LastHwnd));
        foreach (var hWnd in windows)
        {
            if (_retry.ContainsKey(hWnd)) continue;
            var e = Capture(hWnd);
            if (e is null) continue;
            list.Add(e);
            count++;
            if (prevMon.TryGetValue(hWnd, out int before))
            {
                int after = MonitorIndexOf(mons, Basis(e));
                if (before != after)
                    Log?.Invoke($"[진단] 모니터 바뀐 채 저장: {Short(e.Title)} 모니터{before + 1}->{after + 1} 상태={e.ShowCmd} {e.Rect} ({signature})");
            }
        }
        // 닫힌 창 기록은 연결을 끊고, 오래된 것은 버린다.
        foreach (var e in list)
            if (e.Hwnd != IntPtr.Zero && !live.Contains(e.Hwnd)) { e.LastHwnd = e.Hwnd; e.Hwnd = IntPtr.Zero; }
        list.RemoveAll(e => DateTime.Now - e.LastSeen > EntryExpiry);
        // 완전히 닫힌 창은, 같은 창의 더 새로운 기록이 있으면 버린다. 재부팅 전 기록은 아직 안 뜬 창의 것일 수 있어 둔다.
        RemoveOlderDuplicates(list, e => e.Hwnd == IntPtr.Zero && !e.FromPreviousSession && !IsWindow(e.LastHwnd));

        LastSnapshotTime = DateTime.Now;
        // 되돌리기용 기록: 최근 몇 초 동안의 배치 사본을 보관한다.
        _history.Enqueue((LastSnapshotTime.Value, signature, list.Select(Clone).ToList()));
        while (_history.Count > 0 && LastSnapshotTime.Value - _history.Peek().time > HistoryKeep) _history.Dequeue();
        SaveToFile();
        return count;
    }

    private static readonly TimeSpan HistoryKeep = TimeSpan.FromSeconds(20);
    private readonly Queue<(DateTime time, string sig, List<WindowEntry> list)> _history = new();

    private static WindowEntry Clone(WindowEntry e) => new()
    {
        Hwnd = e.Hwnd, LastHwnd = e.LastHwnd, ExePath = e.ExePath, ClassName = e.ClassName, Title = e.Title, ShowCmd = e.ShowCmd,
        Rect = e.Rect, Placement = e.Placement, LastSeen = e.LastSeen, FromPreviousSession = e.FromPreviousSession,
    };

    /// <summary>
    /// 모니터를 빼는 순간 Windows가 창을 먼저 옮기고, 그 위치가 저장될 수 있다.
    /// 구성 변경을 감지하면 직전 <paramref name="window"/> 동안 저장한 내용을 버리고 그 전 배치로 되돌린다.
    /// </summary>
    public void RollBack(string signature, TimeSpan window)
    {
        var cutoff = DateTime.Now - window;
        var older = _history.Where(h => h.sig == signature && h.time <= cutoff).ToList();
        if (older.Count == 0)
        {
            Log?.Invoke($"되돌리기 없음: {window.TotalSeconds:0}초 이전 기록 없음 ({signature})");
            return;
        }
        var (time, _, list) = older[^1];
        _layouts[signature] = list.Select(Clone).ToList();
        _history.Clear();
        _retry.Clear();
        Log?.Invoke($"최근 {window.TotalSeconds:0}초 저장분을 버리고 {time:HH:mm:ss} 배치로 되돌림 ({signature})");
    }

    // 같은 저장 때 함께 기록된 창들은 LastSeen이 거의 같다. 이보다 오래된 같은 창의 기록은 예전 것으로 본다.
    private static readonly TimeSpan SameSnapshot = TimeSpan.FromSeconds(2);

    /// <summary>실행 파일·창 종류·제목이 같은 기록 중 가장 새로운 묶음보다 오래된 것을 지운다.</summary>
    private static int RemoveOlderDuplicates(List<WindowEntry> list, Func<WindowEntry, bool> removable)
    {
        var newest = new Dictionary<(string, string, string), DateTime>();
        foreach (var e in list)
        {
            var key = (e.ExePath, e.ClassName, e.Title);
            if (!newest.TryGetValue(key, out var t) || e.LastSeen > t) newest[key] = e.LastSeen;
        }
        return list.RemoveAll(e => newest[(e.ExePath, e.ClassName, e.Title)] - e.LastSeen > SameSnapshot && removable(e));
    }

    // ── 응답 없는 창 ───────────────────────────────

    private static readonly TimeSpan RetryPeriod = TimeSpan.FromMinutes(5);
    private readonly Dictionary<IntPtr, (WindowEntry entry, bool keepMinimized, DateTime until)> _retry = new();

    /// <summary>응답이 없어 옮기지 못한 창이 다시 응답하면 기록된 자리로 보낸다 (1초마다 호출).</summary>
    public void RetryNotResponding()
    {
        foreach (var (hWnd, r) in _retry.ToList())
        {
            bool expired = DateTime.Now > r.until;
            if (IsWindow(hWnd) && !expired && IsNotResponding(hWnd)) continue;
            _retry.Remove(hWnd);
            if (!IsWindow(hWnd)) continue;
            if (expired) Log?.Invoke($"응답 없는 창 옮기기 포기: {r.entry.Title}");
            else if (Apply(hWnd, r.entry, r.keepMinimized)) Log?.Invoke($"응답을 되찾은 창 배치: {r.entry.Title}");
        }
    }

    private static RECT Basis(WindowEntry e) => e.ShowCmd == SW_SHOWMINIMIZED ? e.Placement.rcNormalPosition : e.Rect;
    private static string Short(string t) => t.Length > 40 ? t[..40] + "…" : t;

    public bool HasLayout(string signature) => _layouts.TryGetValue(signature, out var l) && l.Count > 0;

    // ── 다른 구성의 배치 옮겨 쓰기 ─────────────────────

    private static List<RECT> ParseSignature(string sig)
    {
        var list = new List<RECT>();
        foreach (var part in sig.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var a = part.Split(',');
            var wh = a[2].Split('x');
            int l = int.Parse(a[0]), t = int.Parse(a[1]);
            list.Add(new RECT { Left = l, Top = t, Right = l + int.Parse(wh[0]), Bottom = t + int.Parse(wh[1]) });
        }
        return list;
    }

    /// <summary>
    /// 두 구성의 모니터를 짝짓는다. 모니터 수와 해상도 구성이 같아야 하며,
    /// 해상도별로 왼쪽→오른쪽(같으면 위→아래) 순서대로 짝을 맞춘다. 짝이 안 맞으면 null.
    /// </summary>
    private static Dictionary<int, int>? MapMonitors(List<RECT> from, List<RECT> to)
    {
        if (from.Count != to.Count) return null;
        static string Res(RECT r) => $"{r.Width}x{r.Height}";
        var map = new Dictionary<int, int>();
        foreach (var grp in from.Select((r, i) => (r, i)).GroupBy(x => Res(x.r)))
        {
            var src = grp.OrderBy(x => x.r.Left).ThenBy(x => x.r.Top).ToList();
            var dst = to.Select((r, i) => (r, i)).Where(x => Res(x.r) == grp.Key)
                        .OrderBy(x => x.r.Left).ThenBy(x => x.r.Top).ToList();
            if (src.Count != dst.Count) return null;
            for (int k = 0; k < src.Count; k++) map[src[k].i] = dst[k].i;
        }
        return map;
    }

    private static int MonitorIndexOf(List<RECT> mons, RECT r)
    {
        int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
        for (int i = 0; i < mons.Count; i++)
            if (cx >= mons[i].Left && cx < mons[i].Right && cy >= mons[i].Top && cy < mons[i].Bottom) return i;
        // 중심이 화면 밖이면 가장 가까운 모니터
        return Enumerable.Range(0, mons.Count).OrderBy(i =>
        {
            int dx = Math.Max(0, Math.Max(mons[i].Left - cx, cx - mons[i].Right));
            int dy = Math.Max(0, Math.Max(mons[i].Top - cy, cy - mons[i].Bottom));
            return (long)dx * dx + (long)dy * dy;
        }).First();
    }

    private static RECT Shift(RECT r, int dx, int dy) =>
        new() { Left = r.Left + dx, Top = r.Top + dy, Right = r.Right + dx, Bottom = r.Bottom + dy };

    /// <summary>배치 하나를 다른 모니터 구성 좌표로 옮긴 복사본을 만든다.</summary>
    private static List<WindowEntry>? Translate(List<WindowEntry> src, string fromSig, string toSig)
    {
        var from = ParseSignature(fromSig);
        var to = ParseSignature(toSig);
        var map = MapMonitors(from, to);
        if (map is null) return null;

        var result = new List<WindowEntry>(src.Count);
        foreach (var e in src)
        {
            var basis = e.ShowCmd == SW_SHOWMINIMIZED ? e.Placement.rcNormalPosition : e.Rect;
            int oi = MonitorIndexOf(from, basis);
            var o = from[oi];
            var n = to[map[oi]];
            int dx = n.Left - o.Left, dy = n.Top - o.Top;

            var p = e.Placement;
            p.rcNormalPosition = Shift(p.rcNormalPosition, dx, dy);
            p.ptMaxPosition = new POINT { X = p.ptMaxPosition.X + dx, Y = p.ptMaxPosition.Y + dy };
            result.Add(new WindowEntry
            {
                Hwnd = e.Hwnd, LastHwnd = e.LastHwnd, ExePath = e.ExePath, ClassName = e.ClassName, Title = e.Title,
                FromPreviousSession = e.FromPreviousSession,
                ShowCmd = e.ShowCmd, Rect = Shift(e.Rect, dx, dy), Placement = p, LastSeen = e.LastSeen,
            });
        }
        return result;
    }

    /// <summary>
    /// 이 구성으로 저장된 배치가 없으면, 모니터 수·해상도가 같은 다른 구성(가장 최근 것)의
    /// 배치를 모니터 순서에 맞게 옮겨서 이 구성의 배치로 삼는다.
    /// </summary>
    public bool TryAdoptLayout(string signature)
    {
        if (HasLayout(signature)) return false;
        var donors = _layouts.Where(kv => kv.Key != signature && kv.Value.Count > 0)
            .Select(kv => (sig: kv.Key, list: kv.Value, last: kv.Value.Max(e => e.LastSeen)))
            .OrderByDescending(x => x.last);
        foreach (var d in donors)
        {
            var moved = Translate(d.list, d.sig, signature);
            if (moved is null) continue;
            _layouts[signature] = moved;
            Log?.Invoke($"저장된 배치가 없어 다른 구성의 배치를 옮겨 씀: {d.sig} -> {signature} (창 {moved.Count}개)");
            SaveToFile(force: true);
            return true;
        }
        return false;
    }

    /// <summary>시험용: 현재 배치를 가상 구성으로 옮겼다가 되돌렸을 때 원래와 같은지 확인.</summary>
    public (bool ok, string detail) TestAdoptRoundTrip(string realSig)
    {
        if (!_layouts.TryGetValue(realSig, out var original)) return (false, "저장된 배치 없음");
        // 가상 구성: 모니터 순서를 뒤집어 왼쪽부터 다시 붙인 배치
        var mons = ParseSignature(realSig).OrderByDescending(r => r.Left).ToList();
        int x = 0;
        var parts = mons.Select(r => { var s = $"{x},{r.Top},{r.Width}x{r.Height}"; x += r.Width; return s; }).ToList();
        parts.Sort(StringComparer.Ordinal);
        string fakeSig = string.Join("|", parts);

        var moved = Translate(original, realSig, fakeSig);
        if (moved is null) return (false, "가상 구성으로 옮기기 실패");
        _layouts.Remove(realSig);
        _layouts[fakeSig] = moved;
        bool adopted = TryAdoptLayout(realSig);
        var back = _layouts.GetValueOrDefault(realSig);
        _layouts.Remove(fakeSig);
        _layouts[realSig] = original;
        if (!adopted || back is null) return (false, "되돌리기 실패");

        int diff = original.Zip(back).Count(z => !z.First.Rect.SameAs(z.Second.Rect)
            || !z.First.Placement.rcNormalPosition.SameAs(z.Second.Placement.rcNormalPosition));
        return (diff == 0, $"가상 구성 {fakeSig} 왕복, 위치가 달라진 창 {diff}개");
    }

    // ── 복원 ─────────────────────────────────────

    /// <summary>
    /// 현재 열린 창들을 저장된 배치로 되돌린다.
    /// 같은 창(핸들)으로 기록된 창만 옮긴다. 예외로, 재부팅 전 기록과 제목까지 똑같은 일반 창은 그 자리로 보낸다.
    /// </summary>
    /// <summary>지금 보이는 창들의 위치 (복원 직후 기준점용).</summary>
    public static Dictionary<IntPtr, RECT> CurrentRects()
    {
        var d = new Dictionary<IntPtr, RECT>();
        foreach (var h in GetAppWindows()) if (GetWindowRect(h, out var r)) d[h] = r;
        return d;
    }

    /// <param name="baseline">
    /// 앞선 복원 직후의 창 위치. 주어지면 그 뒤로 사용자가 직접 옮긴 창은 건너뛴다 (2회차 복원용).
    /// </param>
    public int Restore(string signature, Dictionary<IntPtr, RECT>? baseline = null)
    {
        if (!_layouts.TryGetValue(signature, out var list)) return 0;
        int moved = 0;
        _retry.Clear();
        foreach (var hWnd in GetAppWindows())
        {
            // 최소화된 창의 좌표는 -32000이다. 앞선 복원 때 보이던 창이 지금 최소화돼 있으면 사용자가 내린 것이다.
            if (baseline != null && baseline.TryGetValue(hWnd, out var was)
                && GetWindowRect(hWnd, out var now) && !now.SameAs(was)
                && (IsIconic(hWnd) ? was.Left > -32000 : GetForegroundWindow() == hWnd))
            {
                Log?.Invoke($"[진단] 건너뜀: 복원 뒤 사용자가 옮긴 창 {Short(GetTitle(hWnd))}");
                continue;
            }
            string exe = ExePathOf(hWnd), cls = GetClass(hWnd);
            var entry = list.FirstOrDefault(e => e.Hwnd == hWnd && e.ExePath == exe && e.ClassName == cls)
                        // 모니터를 빼는 사이 잠깐 숨겨져 연결이 끊긴 창 (알캡처 실행창 등)
                        ?? list.Where(e => e.Hwnd == IntPtr.Zero && e.LastHwnd == hWnd && e.ExePath == exe && e.ClassName == cls)
                               .OrderByDescending(e => e.LastSeen).FirstOrDefault()
                        ?? FindPreviousSessionEntry(list, hWnd);
            if (entry is null)
            {
                if (IsNormalAppWindow(hWnd) || list.Any(e => e.ExePath == exe && e.ClassName == cls))
                    Log?.Invoke($"[진단] 기록 없음(건너뜀): {Short(GetTitle(hWnd))}");
                continue;
            }
            entry.Hwnd = hWnd;
            _diagSignature = signature;
            if (Apply(hWnd, entry)) moved++;
        }
        _diagSignature = null;
        return moved;
    }

    /// <summary>
    /// 숨겨져 있다가 다시 나타난 창(알캡처 실행창처럼 트레이로 숨는 창)의 기록을 찾는다.
    /// 숨겨진 뒤 모니터 구성이 바뀐 경우만 대상: 그 사이 창이 다른 모니터에 뜰 수 있기 때문.
    /// </summary>
    private WindowEntry? FindReshownEntry(string signature, IntPtr hWnd, DateTime lastConfigChange)
    {
        if (!_layouts.TryGetValue(signature, out var list)) return null;
        string exe = ExePathOf(hWnd), cls = GetClass(hWnd);
        var latest = list.Where(e => e.Hwnd == IntPtr.Zero && e.LastHwnd == hWnd && e.ExePath == exe && e.ClassName == cls)
                         .OrderByDescending(e => e.LastSeen).FirstOrDefault();
        return latest is not null && latest.LastSeen < lastConfigChange ? latest : null;
    }

    public bool IsReshownWindow(string signature, IntPtr hWnd, DateTime lastConfigChange) =>
        FindReshownEntry(signature, hWnd, lastConfigChange) is not null;

    /// <summary>다시 나타난 창을 숨겨지기 전 자리로 보낸다.</summary>
    public bool PlaceReshownWindow(string signature, IntPtr hWnd, DateTime lastConfigChange)
    {
        var entry = FindReshownEntry(signature, hWnd, lastConfigChange);
        if (entry is null) return false;
        entry.Hwnd = hWnd;
        _diagSignature = signature;
        try { return Apply(hWnd, entry, keepMinimized: true); } finally { _diagSignature = null; }
    }

    /// <summary>새로 나타난 창 하나를 재부팅 전 기록의 자리로 보낸다.</summary>
    public bool PlaceNewWindow(string signature, IntPtr hWnd)
    {
        if (!_layouts.TryGetValue(signature, out var list)) return false;
        var entry = FindPreviousSessionEntry(list, hWnd);
        if (entry is null) return false;
        entry.Hwnd = hWnd;
        return Apply(hWnd, entry, keepMinimized: true);
    }

    /// <summary>
    /// 재부팅 전(파일에서 불러온) 기록 중 아직 짝이 없고, 실행 파일·창 종류·제목이 모두 같은 기록을 찾는다.
    /// 제목이 다르면 같은 프로그램이어도 짝짓지 않는다 (아웃룩 메일 창, 캡처 결과창 등이 엉뚱하게 옮겨지는 것 방지).
    /// 팝업·항상 위 창처럼 일반 작업 창이 아닌 창은 대상에서 뺀다.
    /// </summary>
    private static WindowEntry? FindPreviousSessionEntry(List<WindowEntry> list, IntPtr hWnd)
    {
        if (!IsNormalAppWindow(hWnd)) return null;
        string exe = ExePathOf(hWnd), cls = GetClass(hWnd), title = GetTitle(hWnd);
        var matches = list.Where(e => e.FromPreviousSession && !e.IsBound
                                      && e.ExePath == exe && e.ClassName == cls && e.Title == title).ToList();
        if (matches.Count == 0) return null;
        // 가장 최근에 함께 저장된 기록만 본다. 그 안에서도 자리가 서로 다르면 어느 것인지 알 수 없으니 옮기지 않는다.
        var last = matches.Max(e => e.LastSeen);
        var recent = matches.Where(e => last - e.LastSeen <= SameSnapshot).ToList();
        var first = recent[0];
        return recent.All(e => e.ShowCmd == first.ShowCmd && Basis(e).SameAs(Basis(first))) ? first : null;
    }

    /// <summary>크기 조절 테두리·최대화 버튼·제목 표시줄이 있고 항상 위가 아닌, 일반 작업 창인지.</summary>
    public static bool IsNormalAppWindow(IntPtr hWnd)
    {
        const long WS_CAPTION = 0x00C00000L, WS_THICKFRAME = 0x00040000L, WS_MAXIMIZEBOX = 0x00010000L;
        const long WS_EX_TOPMOST = 0x00000008L;
        long style = GetWindowLongPtr(hWnd, -16).ToInt64();
        long ex = GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
        return (style & WS_CAPTION) == WS_CAPTION && (style & WS_THICKFRAME) != 0
            && (style & WS_MAXIMIZEBOX) != 0 && (ex & WS_EX_TOPMOST) == 0;
    }

    /// <summary>창 하나를 기록된 상태로 옮긴다. 이미 같은 위치면 건드리지 않는다.</summary>
    private string? _diagSignature; // 복원 중일 때만 설정: 건너뛴 이유를 로그로 남긴다.

    private void Diag(string msg) { if (_diagSignature != null) Log?.Invoke("[진단] " + msg); }

    private string MonNo(RECT r) =>
        _diagSignature is null ? "?" : (MonitorIndexOf(ParseSignature(_diagSignature), r) + 1).ToString();

    /// <summary>창 상태(위치·복원 위치·최대화/최소화)를 비교용으로 읽는다.</summary>
    private static (RECT rect, RECT normal, bool zoomed, bool iconic, int flags) StateOf(IntPtr hWnd)
    {
        GetWindowRect(hWnd, out var r);
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        GetWindowPlacement(hWnd, ref wp);
        return (r, wp.rcNormalPosition, IsZoomed(hWnd), IsIconic(hWnd), wp.flags);
    }

    private static bool SameState((RECT rect, RECT normal, bool zoomed, bool iconic, int flags) a, (RECT rect, RECT normal, bool zoomed, bool iconic, int flags) b) =>
        a.rect.SameAs(b.rect) && a.normal.SameAs(b.normal) && a.zoomed == b.zoomed && a.iconic == b.iconic && a.flags == b.flags;

    /// <summary>
    /// 창을 옮기고, 실제로 바뀌었는지 확인한다. 관리자 권한으로 실행된 창은 일반 권한 프로그램이 옮길 수 없어
    /// 아무 변화가 없으므로, 이동한 것으로 세지 않고 로그에 남긴다.
    /// </summary>
    /// <param name="keepMinimized">
    /// true면 최소화된 창을 펼치지 않고 나중에 열릴 위치만 맞춘다 (새로 뜨거나 다시 나타난 창).
    /// 모니터 재연결 복원은 false: Windows가 모니터를 뺄 때 최소화한 창을 다시 펼쳐야 한다.
    /// </param>
    private bool Apply(IntPtr hWnd, WindowEntry e, bool keepMinimized = false)
    {
        if (IsNotResponding(hWnd))
        {
            _retry[hWnd] = (e, keepMinimized, DateTime.Now + RetryPeriod);
            Log?.Invoke($"응답 없는 창이라 나중에 옮김: {e.Title}");
            return false;
        }
        var before = StateOf(hWnd);
        var foreground = GetForegroundWindow();
        bool applied = keepMinimized && IsIconic(hWnd) ? ApplyMinimized(hWnd, e) : ApplyCore(hWnd, e);
        // 최대화(SW_SHOWMAXIMIZED)는 창을 활성화한다. 사용자가 쓰던 창으로 포커스를 돌려놓는다.
        if (applied && foreground != IntPtr.Zero && foreground != hWnd && GetForegroundWindow() == hWnd)
            SetForegroundWindow(foreground);
        if (!applied) return false;
        if (SameState(before, StateOf(hWnd)))
        {
            Log?.Invoke($"이동 실패 (관리자 권한 창 등): {e.Title}");
            return false;
        }
        return true;
    }

    /// <summary>최소화된 창을 최소화된 채로 두고, 나중에 열릴 위치만 기록에 맞춘다.</summary>
    private bool ApplyMinimized(IntPtr hWnd, WindowEntry e)
    {
        const int WPF_RESTORETOMAXIMIZED = 0x2;
        var cur = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hWnd, ref cur)) return false;
        var wp = e.Placement;
        bool maximize = e.ShowCmd == SW_SHOWMAXIMIZED || (e.ShowCmd == SW_SHOWMINIMIZED && (wp.flags & WPF_RESTORETOMAXIMIZED) != 0);
        if (cur.rcNormalPosition.SameAs(wp.rcNormalPosition) && ((cur.flags & WPF_RESTORETOMAXIMIZED) != 0) == maximize)
        {
            Diag($"건너뜀: {Short(e.Title)} 최소화 상태이고 복원 위치 같음");
            return false;
        }
        wp.length = Marshal.SizeOf<WINDOWPLACEMENT>();
        wp.flags = maximize ? WPF_RESTORETOMAXIMIZED : 0;
        wp.showCmd = SW_SHOWMINNOACTIVE;
        SetWindowPlacement(hWnd, ref wp);
        Log?.Invoke($"최소화 상태 유지, 열릴 위치만 맞춤: {e.Title} -> {wp.rcNormalPosition}");
        return true;
    }

    private bool ApplyCore(IntPtr hWnd, WindowEntry e)
    {
        const uint flags = SWP_NOZORDER | SWP_NOACTIVATE;
        GetWindowRect(hWnd, out var cur);
        bool iconic = IsIconic(hWnd), zoomed = IsZoomed(hWnd);
        string state = iconic ? "최소화" : zoomed ? "최대화" : "보통";
        var curBasis = cur;
        if (iconic)
        {
            var cwp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hWnd, ref cwp)) curBasis = cwp.rcNormalPosition;
        }
        Diag($"대상: {Short(e.Title)} 현재 {state} 모니터{MonNo(curBasis)} {cur} / 기록 상태={e.ShowCmd} 모니터{MonNo(Basis(e))} {e.Rect} (기록 {e.LastSeen:HH:mm:ss})");

        switch (e.ShowCmd)
        {
            case SW_SHOWMAXIMIZED:
            {
                var target = e.Rect;
                if (zoomed && MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST) == MonitorFromRect(ref target, MONITOR_DEFAULTTONEAREST))
                {
                    Diag("  → 건너뜀: 이미 같은 모니터에서 최대화");
                    return false;
                }
                var wp = e.Placement;
                wp.length = Marshal.SizeOf<WINDOWPLACEMENT>();
                wp.showCmd = SW_SHOWNOACTIVATE;
                if (zoomed || iconic) ShowWindow(hWnd, SW_SHOWNOACTIVATE);
                SetWindowPlacement(hWnd, ref wp);
                SetWindowPlacement(hWnd, ref wp);
                ShowWindow(hWnd, SW_SHOWMAXIMIZED);
                GetWindowRect(hWnd, out var after);
                Log?.Invoke($"최대화 복원: {e.Title} -> {after}");
                return true;
            }
            case SW_SHOWMINIMIZED:
            {
                // 사용자가 지금 보고 있는 창은 최소화하지 않는다. 최소화된 경우 복원 위치만 맞춘다.
                if (!iconic)
                {
                    // 사용자가 지금 보고 있는 창은 최소화하지 않되, 기록된 모니터로는 옮긴다.
                    // (최소화해 둔 창을 노트북만 쓰는 동안 열어 보면 노트북 화면에 남는 문제)
                    var normal = e.Placement.rcNormalPosition;
                    if (MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST) == MonitorFromRect(ref normal, MONITOR_DEFAULTTONEAREST))
                    {
                        Diag("  → 건너뜀: 기록은 최소화, 지금 보이는 창이 이미 같은 모니터");
                        return false;
                    }
                    const int WPF_RESTORETOMAXIMIZED = 0x2;
                    bool maximize = zoomed || (e.Placement.flags & WPF_RESTORETOMAXIMIZED) != 0;
                    var nwp = e.Placement;
                    nwp.length = Marshal.SizeOf<WINDOWPLACEMENT>();
                    nwp.showCmd = SW_SHOWNOACTIVATE;
                    if (zoomed) ShowWindow(hWnd, SW_SHOWNOACTIVATE);
                    SetWindowPlacement(hWnd, ref nwp);
                    SetWindowPlacement(hWnd, ref nwp);
                    if (maximize) ShowWindow(hWnd, SW_SHOWMAXIMIZED);
                    GetWindowRect(hWnd, out var moved);
                    Log?.Invoke($"최소화 기록 창을 원래 모니터로 이동{(maximize ? "(최대화)" : "")}: {e.Title} -> {moved}");
                    return true;
                }
                var curWp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                GetWindowPlacement(hWnd, ref curWp);
                if (curWp.rcNormalPosition.SameAs(e.Placement.rcNormalPosition)) { Diag("  → 건너뜀: 복원 위치 같음"); return false; }
                var wp = e.Placement;
                wp.length = Marshal.SizeOf<WINDOWPLACEMENT>();
                wp.showCmd = SW_SHOWMINNOACTIVE;
                SetWindowPlacement(hWnd, ref wp);
                return true;
            }
            default:
            {
                if (!iconic && !zoomed && cur.SameAs(e.Rect)) { Diag("  → 건너뜀: 위치 같음"); return false; }
                if (iconic || zoomed) ShowWindow(hWnd, SW_SHOWNOACTIVATE);
                // 최대화였다가 최소화된 창은 먼저 최대화로 돌아오므로, 한 번 더 보통 창으로 바꾼다.
                if (IsZoomed(hWnd)) ShowWindow(hWnd, SW_SHOWNOACTIVATE);
                var r = e.Rect;
                // 배율(DPI)이 다른 모니터로 옮기면 앱이 크기를 다시 계산하므로 두 번 적용한다.
                SetWindowPos(hWnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, flags);
                SetWindowPos(hWnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, flags);
                Log?.Invoke($"이동: {e.Title} {cur} -> {r}");
                return true;
            }
        }
    }

    /// <summary>시험용: 기록과 실제 위치가 다른 창 목록.</summary>
    public List<string> Verify(string signature)
    {
        var diffs = new List<string>();
        if (!_layouts.TryGetValue(signature, out var list)) return diffs;
        foreach (var e in list.Where(e => e.IsBound))
        {
            GetWindowRect(e.Hwnd, out var cur);
            int state = IsIconic(e.Hwnd) ? SW_SHOWMINIMIZED : IsZoomed(e.Hwnd) ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL;
            if (state != e.ShowCmd || (state == SW_SHOWNORMAL && !cur.SameAs(e.Rect)))
                diffs.Add($"{e.Title}: 저장 {e.ShowCmd}{e.Rect} / 현재 {state}{cur}");
        }
        return diffs;
    }

    // ── 파일 ─────────────────────────────────────

    private byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(FileMagic);
            w.Write(FileVersion);
            w.Write(_layouts.Count);
            foreach (var (sig, list) in _layouts)
            {
                w.Write(sig);
                w.Write(list.Count);
                foreach (var e in list)
                {
                    w.Write(e.ExePath); w.Write(e.ClassName); w.Write(e.Title);
                    w.Write(e.ShowCmd);
                    WriteRect(w, e.Rect);
                    var p = e.Placement;
                    w.Write(p.flags); w.Write(p.showCmd);
                    w.Write(p.ptMinPosition.X); w.Write(p.ptMinPosition.Y);
                    w.Write(p.ptMaxPosition.X); w.Write(p.ptMaxPosition.Y);
                    WriteRect(w, p.rcNormalPosition);
                    w.Write(e.LastSeen.Ticks);
                }
            }
        }
        return ms.ToArray();
    }

    private static void WriteRect(BinaryWriter w, RECT r) { w.Write(r.Left); w.Write(r.Top); w.Write(r.Right); w.Write(r.Bottom); }
    private static RECT ReadRect(BinaryReader r) => new() { Left = r.ReadInt32(), Top = r.ReadInt32(), Right = r.ReadInt32(), Bottom = r.ReadInt32() };

    // 창 제목(브라우저 탭 등)은 자주 바뀌므로, 파일은 최소 이 간격을 두고 쓴다.
    // 메모리의 배치는 1초마다 갱신되고, 파일은 재부팅 대비용이다.
    private static readonly TimeSpan FileWriteInterval = TimeSpan.FromSeconds(60);
    private DateTime _lastFileWrite = DateTime.MinValue;

    /// <summary>메모리의 배치를 지금 바로 파일에 쓴다 (모니터 변경·종료·로그오프 때).</summary>
    public void Flush() => SaveToFile(force: true);

    private void SaveToFile(bool force = false)
    {
        if (!force && DateTime.Now - _lastFileWrite < FileWriteInterval) return;
        try
        {
            var data = Serialize();
            if (_lastSaved is not null && data.AsSpan().SequenceEqual(_lastSaved)) return; // 바뀐 게 없으면 쓰지 않는다.
            _lastFileWrite = DateTime.Now;
            string tmp = _filePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true); // 갑자기 전원이 꺼져도 빈 파일로 바뀌지 않도록 디스크까지 쓴다.
            }
            // 직전 파일은 .bak으로 남겨, 파일이 손상되면 불러올 때 대신 쓴다.
            if (File.Exists(_filePath)) File.Move(_filePath, _filePath + ".bak", overwrite: true);
            File.Move(tmp, _filePath, overwrite: true);
            _lastSaved = data;
        }
        catch (Exception ex) { Log?.Invoke($"저장 실패: {ex.Message}"); }
    }

    public void LoadFromFile()
    {
        string bak = _filePath + ".bak";
        if (File.Exists(_filePath))
        {
            if (TryLoad(_filePath)) return;
            // 손상된 파일은 .bad로 치워 둔다. 그대로 두면 다음 저장 때 정상인 .bak을 덮어쓴다.
            try { File.Move(_filePath, _filePath + ".bad", overwrite: true); }
            catch (Exception ex) { Log?.Invoke($"손상된 파일 옮기기 실패: {ex.Message}"); }
        }
        if (File.Exists(bak) && TryLoad(bak)) Log?.Invoke("백업 파일(layouts.bin.bak)의 배치를 사용합니다.");
    }

    /// <summary>파일 하나를 읽는다. 끝까지 정상으로 읽었을 때만 배치를 바꾼다.</summary>
    private bool TryLoad(string path)
    {
        try
        {
            var loaded = new Dictionary<string, List<WindowEntry>>();
            int removed = 0;
            using var r = new BinaryReader(File.OpenRead(path));
            if (r.ReadUInt32() != FileMagic || r.ReadInt32() != FileVersion) { Log?.Invoke($"{Path.GetFileName(path)} 형식이 달라 무시합니다."); return false; }
            int sigCount = r.ReadInt32();
            for (int i = 0; i < sigCount; i++)
            {
                string sig = r.ReadString();
                int n = r.ReadInt32();
                var list = new List<WindowEntry>(n);
                for (int j = 0; j < n; j++)
                {
                    var e = new WindowEntry
                    {
                        ExePath = r.ReadString(), ClassName = r.ReadString(), Title = r.ReadString(),
                        ShowCmd = r.ReadInt32(), Rect = ReadRect(r),
                    };
                    var p = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                    p.flags = r.ReadInt32(); p.showCmd = r.ReadInt32();
                    p.ptMinPosition = new POINT { X = r.ReadInt32(), Y = r.ReadInt32() };
                    p.ptMaxPosition = new POINT { X = r.ReadInt32(), Y = r.ReadInt32() };
                    p.rcNormalPosition = ReadRect(r);
                    e.Placement = p;
                    e.LastSeen = new DateTime(r.ReadInt64());
                    e.FromPreviousSession = true;
                    list.Add(e);
                }
                removed += RemoveOlderDuplicates(list, _ => true);
                loaded[sig] = list;
            }
            _layouts.Clear();
            foreach (var (sig, list) in loaded) _layouts[sig] = list;
            Log?.Invoke($"{Path.GetFileName(path)} 불러옴: 모니터 구성 {sigCount}개, 창 기록 {loaded.Values.Sum(l => l.Count)}개 (중복 {removed}개 정리)");
            return true;
        }
        catch (Exception ex) { Log?.Invoke($"{Path.GetFileName(path)} 불러오기 실패: {ex.Message}"); return false; }
    }
}
