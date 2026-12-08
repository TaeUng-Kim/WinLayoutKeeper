namespace WinLayoutKeeper;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // 시험 모드: 현재 배치 저장 → 복원 → 저장값과 실제 위치 비교. 결과는 test_result.txt
        if (args.Contains("--test")) return SelfTest();
        // 명령줄 제거 (확인 창 없음): --uninstall --yes
        if (args.Contains("--uninstall") && args.Contains("--yes"))
        {
            var failed = TrayContext.Uninstall();
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wlk_uninstall_result.txt"),
                failed.Count == 0 ? new[] { "OK" } : failed);
            return failed.Count == 0 ? 0 : 1;
        }
        // 아이콘 파일 생성: --make-icon <경로> [미리보기 png 경로]
        if (args.Length >= 2 && args[0] == "--make-icon")
        {
            IconArt.WriteIco(args[1]);
            if (args.Length >= 3) { using var b = IconArt.Draw(256); b.Save(args[2]); }
            return 0;
        }

        using var mutex = new Mutex(true, @"Local\WinLayoutKeeper_SingleInstance", out bool isNew);
        if (!isNew)
        {
            MessageBox.Show("WinLayoutKeeper가 이미 실행 중입니다.", "WinLayoutKeeper",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
        return 0;
    }

    private static int SelfTest()
    {
        ApplicationConfiguration.Initialize();
        var log = new List<string>();
        var path = Path.Combine(Path.GetTempPath(), "wlk_test_layouts.bin");
        File.Delete(path);

        var lm = new LayoutManager(path) { Log = log.Add };
        var (sig, count) = LayoutManager.GetMonitorSignature();
        log.Add($"모니터 {count}대: {sig}");
        var dc = DisplayInfo.GetCounts();
        log.Add(dc is { } d ? $"내장 화면 {d.internalCount}개, 외부 모니터 {d.externalCount}대 → 저장 대상: {DisplayInfo.HasExternalMonitor(count)}"
                            : "화면 종류 조회 실패 (화면 수 기준으로 판단)");
        log.Add($"저장한 창: {lm.Snapshot(sig)}개");
        log.Add($"복원으로 이동한 창: {lm.Restore(sig)}개 (0이어야 정상)");
        var diffs = lm.Verify(sig);
        log.Add($"저장값과 다른 창: {diffs.Count}개");
        log.AddRange(diffs);

        // 저장 1회 소요 시간 측정 (캐시가 채워진 상태 = 실제 1초 주기 동작과 같음)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int runs = 100;
        for (int i = 0; i < runs; i++) lm.Snapshot(sig);
        sw.Stop();
        double ms = sw.Elapsed.TotalMilliseconds / runs;
        log.Add($"저장 1회 평균: {ms:F3}ms ({runs}회) → 1초 주기 CPU 약 {ms / 10:F2}% (코어 1개 기준)");
        var cpu = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        log.Add($"측정 중 실제 CPU 시간: {cpu.TotalMilliseconds:F0}ms");

        // 일반 창 판별 결과 (새 창 자리 잡기 대상에서 빠지는 창)
        var excluded = LayoutManager.GetAppWindows().Where(h => !LayoutManager.IsNormalAppWindow(h))
            .Select(h => $"  제외: {Native.GetTitle(h)} [{Native.GetClass(h)}]").ToList();
        log.Add($"일반 창이 아니라서 새 창 자리 잡기에서 빠지는 창: {excluded.Count}개");
        log.AddRange(excluded);

        // 다른 구성 배치 옮겨 쓰기 왕복 확인
        if (count < 2) log.Add("구성 옮겨 쓰기 시험: 건너뜀 (모니터가 1대라 가상 구성을 만들 수 없음)");
        else
        {
            var (ok, detail) = lm.TestAdoptRoundTrip(sig);
            log.Add($"구성 옮겨 쓰기 시험: {(ok ? "통과" : "실패")} - {detail}");
        }

        // 파일 저장/불러오기 왕복 확인
        var lm2 = new LayoutManager(path) { Log = log.Add };
        lm2.LoadFromFile();
        log.Add($"파일 불러온 뒤 배치 존재: {lm2.HasLayout(sig)}");

        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "wlk_test_result.txt"), log);
        return diffs.Count == 0 ? 0 : 1;
    }
}
