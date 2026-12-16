#include "self_test.hpp"

namespace {

struct ComInitGuard {
    HRESULT hr;
    ComInitGuard() : hr(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED)) {}
    ~ComInitGuard() { if (SUCCEEDED(hr)) CoUninitialize(); }
};

} // namespace

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, PWSTR, int) {
    int64_t entryQpc = apphopper::QpcNow();
    ComInitGuard com;

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);

    if (argc > 1 && wcscmp(argv[1], L"--apply-update") == 0) {
        int rc = apphopper::updates::Apply(argc, argv);
        if (argv) LocalFree(argv);
        return rc;
    }

    bool selfTest = false, hookHealthTest = false, startupBench = false, logRequested = false, disabledFlag = false;
    int popupDelayOverride = -1;
    int idleBenchSeconds = 0;
    std::wstring updateSignal;
    for (int i = 1; i < argc; i++) {
        const wchar_t* a = argv[i];
        if (wcscmp(a, L"--self-test") == 0) selfTest = true;
        else if (wcscmp(a, L"--hook-health-test") == 0) hookHealthTest = true;
        else if (wcscmp(a, L"--startup-bench") == 0) startupBench = true;
        else if (wcscmp(a, L"--idle-bench") == 0 && i + 1 < argc) idleBenchSeconds = _wtoi(argv[++i]);
        else if (wcscmp(a, L"--log") == 0) logRequested = true;
        else if (wcscmp(a, L"--log-verbose") == 0) { logRequested = true; apphopper::g_log.verbose = true; }
        else if (wcscmp(a, L"--disabled") == 0) disabledFlag = true;
        else if (wcscmp(a, L"--update-started") == 0 && i + 1 < argc) updateSignal = argv[++i];
        else if (wcscmp(a, L"--popup-delay-ms") == 0 && i + 1 < argc) popupDelayOverride = apphopper::ClampPopupDelayMs(_wtoi(argv[++i]));
    }
    if (argv) LocalFree(argv);

    apphopper::g_app.hInst = hInst;
    apphopper::g_app.startupQpc = entryQpc;
    apphopper::g_act.enabled = disabledFlag ? false : apphopper::LoadEnabled();
    apphopper::g_app.popupDelayMs = (popupDelayOverride >= 0) ? popupDelayOverride : apphopper::LoadPopupDelayMs();
    apphopper::g_app.updateSignal = std::move(updateSignal);

    if (selfTest || hookHealthTest || startupBench || idleBenchSeconds > 0) {
        SetProcessDPIAware();
        apphopper::CreateMessageWindow(hInst);
        int rc = (idleBenchSeconds > 0) ? apphopper::RunIdleBench(idleBenchSeconds)
               : startupBench ? apphopper::RunStartupBench(entryQpc)
               : hookHealthTest ? apphopper::RunHookHealthTests()
               : apphopper::RunSelfTests();
        if (apphopper::g_app.msgHwnd) {
            DestroyWindow(apphopper::g_app.msgHwnd);
            apphopper::g_app.msgHwnd = nullptr;
        }
        apphopper::g_vdm.Reset();
        return rc;
    }

    apphopper::HandleGuard mutex(CreateMutexW(nullptr, TRUE, L"Local\\AppHopper"));
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        MessageBoxW(nullptr,
                    L"AppHopper is already running.\n\nUse its tray icon to change settings or exit.",
                    L"AppHopper", MB_OK | MB_ICONINFORMATION);
        return 0;
    }

    SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
    SetProcessDPIAware();

    apphopper::g_log.InitHealth(apphopper::LocalHealthLogPath());
    apphopper::g_log.HealthLog(std::string("AppHopper v") + apphopper::WideToUtf8(apphopper::kAppVersion) +
                               "-native starting enabled=" +
                               (apphopper::g_act.enabled ? "True" : "False") +
                               " startupInitMs=" + std::to_string(apphopper::QpcToMs(apphopper::QpcNow() - entryQpc)));
    if (logRequested) apphopper::g_log.OpenVerboseLog();

    apphopper::CreateMessageWindow(hInst);
    apphopper::g_app.wtsRegistered = WTSRegisterSessionNotification(apphopper::g_app.msgHwnd, NOTIFY_FOR_THIS_SESSION) != FALSE;
    apphopper::g_renderer.CreateOverlayWindows(hInst);
    apphopper::g_icons.Init(apphopper::g_app.msgHwnd);

    apphopper::g_hooks.probeTag.store(static_cast<ULONG_PTR>(0x41504850u ^ GetCurrentProcessId()), std::memory_order_release);
    apphopper::InstallKeyboardHook("startup");
    apphopper::InstallForegroundHook();
    apphopper::InstallWindowEventHooks();
    apphopper::g_log.HealthLog("startup hooks installed at " +
                               std::to_string(apphopper::QpcToMs(apphopper::QpcNow() - entryQpc)) +
                               "ms uiAccess=" + (apphopper::QueryProcessUIAccess() ? "True" : "False") +
                               " band=" + std::to_string(apphopper::QueryWindowBand(apphopper::g_renderer.panelHwnd)) +
                               " hookTid=" + std::to_string(apphopper::g_hooks.threadId));

    apphopper::g_app.trayIcon = apphopper::MakeTrayIcon();
    NOTIFYICONDATAW& nid = apphopper::g_app.nid;
    nid.cbSize = sizeof(nid);
    nid.hWnd = apphopper::g_app.msgHwnd;
    nid.uID = apphopper::kTrayIconId;
    nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    nid.uCallbackMessage = apphopper::WM_APP_TRAY;
    nid.hIcon = apphopper::g_app.trayIcon;
    std::wstring tip = apphopper::FormatTrayTooltip(apphopper::kAppVersion);
    std::wcsncpy(nid.szTip, tip.c_str(), 127);
    nid.szTip[127] = L'\0';
    apphopper::EnsureTrayIcon(false);

    SetTimer(apphopper::g_app.msgHwnd, apphopper::kTimerHookHealth, 2000, nullptr);
    if (!apphopper::g_app.updateSignal.empty()) SetTimer(apphopper::g_app.msgHwnd, apphopper::kTimerUpdateSignal, 500, nullptr);
    SetTimer(apphopper::g_app.msgHwnd, apphopper::kTimerWarmup, 150, nullptr);
    SetTimer(apphopper::g_app.msgHwnd, apphopper::kTimerFirstPump, 1, nullptr);

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    apphopper::UninstallWindowEventHooks();
    apphopper::UninstallForegroundHook();
    apphopper::UninstallKeyboardHook();
    apphopper::StopHookThread();
    if (apphopper::g_app.wtsRegistered) WTSUnRegisterSessionNotification(apphopper::g_app.msgHwnd);
    apphopper::g_log.HealthLog("stopped");
    apphopper::EndSession();
    apphopper::g_icons.Shutdown();
    apphopper::g_renderer.DestroyOverlayWindows();
    if (apphopper::g_app.trayAdded) Shell_NotifyIconW(NIM_DELETE, &nid);
    if (apphopper::g_app.trayIcon) DestroyIcon(apphopper::g_app.trayIcon);
    if (apphopper::g_app.msgHwnd) DestroyWindow(apphopper::g_app.msgHwnd);
    apphopper::g_log.CloseVerboseLog();
    apphopper::g_log.ShutdownHealth(500);
    apphopper::g_vdm.Reset();
    return 0;
}
