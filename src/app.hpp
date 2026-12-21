#pragma once

#include "autostart.hpp"
#include "hooks.hpp"
#include "icons.hpp"
#include "renderer.hpp"
#include "updater.hpp"

namespace apphopper {

struct AppState {
    HWND msgHwnd = nullptr;
    HINSTANCE hInst = nullptr;
    NOTIFYICONDATAW nid{};
    HICON trayIcon = nullptr;
    bool trayAdded = false;
    bool updateBusy = false;

    std::vector<AppEntry> apps;
    HWND sessionForeground = nullptr;
    std::wstring sessionForegroundExe;
    int index = 0;
    int pageStart = 0;
    logic::OverlayLayout layout{};
    RECT work{};
    double scale = 1.0;
    bool sessionLight = false;
    ArgbColor sessionAccent{255, 0, 120, 215};

    int popupDelayMs = kDefaultPopupDelayMs;
    bool overlayRevealed = false;
    int64_t moveCount = 0;
    int64_t moveTotalTicks = 0;
    int64_t moveMaxTicks = 0;

    int64_t startupQpc = 0;
    std::wstring updateSignal;
    bool wtsRegistered = false;
    UINT taskbarCreatedMsg = 0;
    HWND lastShellTrayWnd = nullptr;
    int trayRetryCount = 0;
};

inline AppState g_app;

inline void EnsureTrayIcon(bool forceReadd, const char* reason = nullptr) {
    if (!g_app.nid.hWnd || !IsWindow(g_app.nid.hWnd)) return;
    g_app.lastShellTrayWnd = FindWindowW(L"Shell_TrayWnd", nullptr);
    if (forceReadd && g_app.trayAdded) {
        Shell_NotifyIconW(NIM_DELETE, &g_app.nid);
        g_app.trayAdded = false;
    }
    if (!g_app.trayAdded) {
        g_app.trayAdded = Shell_NotifyIconW(NIM_ADD, &g_app.nid) != FALSE;
        if (g_app.trayAdded) {
            g_app.trayRetryCount = 0;
            if (g_app.msgHwnd) KillTimer(g_app.msgHwnd, kTimerTrayRetry);
            if (reason) g_log.HealthLog(std::string("tray icon restored: ") + reason);
        } else {
            if (reason && g_app.trayRetryCount == 0) {
                g_log.HealthLog(std::string("tray icon add failed: ") + reason + " err=" + std::to_string(GetLastError()));
            }
            if (g_app.msgHwnd && g_app.trayRetryCount < 15) {
                g_app.trayRetryCount++;
                SetTimer(g_app.msgHwnd, kTimerTrayRetry, 1000, nullptr);
            }
        }
    }
}

inline void HandleShellRestart(const char* reason) {
    g_windowStateEpoch++;
    g_vdm.Reset();
    InitVirtualDesktopManager();
    g_renderer.InvalidateCache();
    if (!g_session) g_renderer.PromoteOverlayTopmost(true);
    if (g_act.enabled) RequestHookRecovery(reason ? reason : "shell restart");
    g_app.trayRetryCount = 0;
    EnsureTrayIcon(true, reason);
}

inline void CheckShellRestarted() {
    if (g_exitRequested || !g_app.nid.hWnd) return;
    HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
    if (tray && g_app.lastShellTrayWnd && tray != g_app.lastShellTrayWnd) {
        HandleShellRestart("Shell_TrayWnd changed");
        return;
    }
    if (!g_app.trayAdded && tray) {
        EnsureTrayIcon(false, "tray missing");
    }
}

inline double MonitorScale(HWND hwnd, RECT& workOut) {
    HMONITOR m = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
    MONITORINFO mi{sizeof(mi)};
    if (m && GetMonitorInfoW(m, &mi)) workOut = mi.rcWork;
    else workOut = RECT{0, 0, 1920, 1080};
    UINT dx = 96, dy = 96;
    if (m && SUCCEEDED(GetDpiForMonitor(m, MDT_EFFECTIVE_DPI, &dx, &dy)) && dx != 0) {
        return dx / 96.0;
    }
    return 1.0;
}

inline void SetSessionActive(bool active) {
    g_session = active;
    if (g_app.msgHwnd && IsWindow(g_app.msgHwnd)) {
        if (active) SetTimer(g_app.msgHwnd, kTimerSessionWatchdog, 30, nullptr);
        else KillTimer(g_app.msgHwnd, kTimerSessionWatchdog);
    }
}

inline void EndSession(bool keepMouseHook = false, bool asyncThumbs = false) {
    SetSessionActive(false);
    if (g_app.msgHwnd) {
        KillTimer(g_app.msgHwnd, kTimerRevealDelay);
        KillTimer(g_app.msgHwnd, kTimerLiveRefresh);
        KillTimer(g_app.msgHwnd, kTimerIconRefresh);
    }
    g_app.overlayRevealed = false;
    g_hooks.navKeysDownMask.store(0, std::memory_order_release);
    UpdateHookHealthTimerInterval();
    if (g_app.moveCount > 0) {
        double avgMs = (QpcToUs(g_app.moveTotalTicks) / 1000.0) / static_cast<double>(g_app.moveCount);
        double maxMs = QpcToUs(g_app.moveMaxTicks) / 1000.0;
        char buf[128];
        std::snprintf(buf, sizeof(buf), "perf moves count=%lld avgMs=%.2f maxMs=%.2f",
                      static_cast<long long>(g_app.moveCount), avgMs, maxMs);
        g_log.HealthLog(buf);
        g_app.moveCount = 0;
        g_app.moveTotalTicks = 0;
        g_app.moveMaxTicks = 0;
    }
    if (!keepMouseHook && !g_hooks.swallowMouseUp.load(std::memory_order_acquire)) UninstallMouseHook();
    g_renderer.HideOverlay(g_app.msgHwnd, &g_app.apps, asyncThumbs);
    g_app.apps.clear();
    g_app.sessionForeground = nullptr;
    g_app.sessionForegroundExe.clear();
    if (asyncThumbs) g_renderer.TrimGraphics();
}

inline void ShowSessionOverlay(int64_t tStart = 0, int64_t tEnum = 0, int64_t tSort = 0, uint32_t perfQueue = 0, bool foregroundWasObserved = false) {
    if (!g_session || g_app.overlayRevealed) return;
    if (g_app.msgHwnd) KillTimer(g_app.msgHwnd, kTimerRevealDelay);

    int64_t tBegin = tStart != 0 ? tStart : QpcNow();
    int64_t tOverlay0 = QpcNow();
    int iconsBefore = g_icons.queuedCount;
    for (auto& e : g_app.apps) e.icon = g_icons.CachedIcon(e.exe, e.reprHwnd);
    int64_t tIcons = QpcNow();

    g_app.sessionLight = g_theme.LightTheme();
    g_app.sessionAccent = g_theme.AccentColor();
    g_renderer.PreparePanel(g_app.layout, g_app.sessionLight, true);
    int64_t tPanel = QpcNow();

    g_renderer.RegisterThumbnails(g_app.apps, g_app.layout, g_app.pageStart);
    int64_t tThumbs = QpcNow();

    bool rendered = g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                                   g_app.sessionLight, g_app.sessionAccent);
    if (!rendered) {
        g_log.HealthLog("overlay render retry after graphics reset");
        rendered = g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                                   g_app.sessionLight, g_app.sessionAccent);
        if (!rendered) g_log.HealthLog("overlay render failed after retry");
    }
    int64_t tChrome = QpcNow();

    bool onTop = g_renderer.RevealOverlay(g_app.layout, g_app.sessionForeground);
    if (!onTop && g_app.hInst) {
        g_log.HealthLog("overlay buried after topmost bounce; recreating overlay windows");
        g_renderer.DestroyOverlayWindows();
        if (g_renderer.CreateOverlayWindows(g_app.hInst)) {
            g_renderer.PreparePanel(g_app.layout, g_app.sessionLight, true);
            g_renderer.RegisterThumbnails(g_app.apps, g_app.layout, g_app.pageStart);
            g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                            g_app.sessionLight, g_app.sessionAccent);
            g_renderer.RevealOverlay(g_app.layout, g_app.sessionForeground);
        }
    }
    int64_t tReveal = QpcNow();

    RECT panelRc{g_app.layout.panelX, g_app.layout.panelY,
                 g_app.layout.panelX + g_app.layout.panelW,
                 g_app.layout.panelY + g_app.layout.panelH};
    UpdateHitTestSnapshot(panelRc, g_app.pageStart, g_app.layout, g_hooks.sessionSeq.load(std::memory_order_acquire));
    InstallMouseHook();
    if (g_app.msgHwnd) SetTimer(g_app.msgHwnd, kTimerLiveRefresh, 120, nullptr);
    g_app.overlayRevealed = true;

    int64_t iconsUs = QpcToUs(tIcons - tOverlay0);
    int64_t panelUs = QpcToUs((tPanel - tIcons) + (tReveal - tChrome));
    int64_t thumbsUs = QpcToUs(tThumbs - tPanel);
    int64_t chromeUs = QpcToUs(tChrome - tThumbs);
    int64_t revealUs = QpcToUs(tReveal - tChrome);
    int64_t totalUs = QpcToUs(tReveal - tBegin);

    char buf[384];
    if (tStart != 0) {
        std::snprintf(buf, sizeof(buf),
                      "perf start fastPath=False enum=%lld enumUs=%lld sortUs=%lld iconsUs=%lld panelUs=%lld "
                      "thumbsUs=%lld chromeUs=%lld revealUs=%lld total=%lld totalUs=%lld newIcons=%d apps=%zu "
                      "queue=%u ready=%lld foregroundObserved=%s",
                      static_cast<long long>(QpcToMs(tEnum - tStart)),
                      static_cast<long long>(QpcToUs(tEnum - tStart)),
                      static_cast<long long>(QpcToUs(tSort - tEnum)),
                      static_cast<long long>(iconsUs), static_cast<long long>(panelUs),
                      static_cast<long long>(thumbsUs), static_cast<long long>(chromeUs),
                      static_cast<long long>(revealUs), static_cast<long long>(totalUs / 1000),
                      static_cast<long long>(totalUs), g_icons.queuedCount - iconsBefore, g_app.apps.size(),
                      perfQueue, static_cast<long long>(totalUs / 1000), foregroundWasObserved ? "True" : "False");
    } else {
        std::snprintf(buf, sizeof(buf),
                      "perf reveal iconsUs=%lld panelUs=%lld thumbsUs=%lld chromeUs=%lld revealUs=%lld totalUs=%lld "
                      "newIcons=%d apps=%zu",
                      static_cast<long long>(iconsUs), static_cast<long long>(panelUs),
                      static_cast<long long>(thumbsUs), static_cast<long long>(chromeUs),
                      static_cast<long long>(revealUs), static_cast<long long>(totalUs),
                      g_icons.queuedCount - iconsBefore, g_app.apps.size());
    }
    g_log.HealthLog(buf);
}

inline void StartSession(bool reverse) {
    int64_t tStart = QpcNow();
    uint32_t perfQueue = CurrentTick() - g_hooks.hookEventTime.load(std::memory_order_acquire);
    HWND fgRaw = GetForegroundWindow();
    if (!fgRaw) { g_log.Log("start aborted: no foreground window"); return; }
    std::wstring fgExe = WindowExeCore(fgRaw);
    if (fgExe.empty()) {
        g_log.Log("start aborted: no exe for fg " + FormatHexPtr(fgRaw));
        return;
    }
    HWND fg = RepresentativeOf(fgRaw);
    if (!fg || !IsWindowVisible(fg)) fg = fgRaw;
    HWND fgEntry = EntryHandleForForeground(fg);
    if (fgEntry != fg) {
        fg = fgEntry;
        fgExe = WindowExeCore(fg);
        if (fgExe.empty()) return;
    }
    ClearPendingForeground();
    bool foregroundWasObserved = SyncForegroundMru(fg, true);
    g_hooks.sessionSeq.fetch_add(1, std::memory_order_acq_rel);
    CancelDeferredActivation();

    RECT work{};
    double scale = MonitorScale(fg, work);
    auto order = EnumerateEntries(fg, fgExe);
    int64_t tEnum = QpcNow();
    if (order.empty()) {
        EndSession();
        return;
    }

    g_app.scale = scale;
    g_app.work = work;
    logic::ComputeLayout(work, static_cast<int>(order.size()), g_app.scale, g_app.layout);
    g_app.scale = g_app.layout.scale;

    g_app.apps = std::move(order);
    bool fgPinned = SortSessionEntries(fg, g_app.apps, foregroundWasObserved);
    g_app.index = logic::InitialIndex(static_cast<int>(g_app.apps.size()), reverse, fgPinned);
    g_app.pageStart = logic::PageStartFor(g_app.index, static_cast<int>(g_app.apps.size()), g_app.layout.pageSize);
    int64_t tSort = QpcNow();

    g_app.moveCount = 0; g_app.moveTotalTicks = 0; g_app.moveMaxTicks = 0;
    g_app.overlayRevealed = false;
    g_app.sessionForeground = fg;
    g_app.sessionForegroundExe = fgExe;
    SetSessionActive(true);
    UpdateHookHealthTimerInterval();
    if (g_hooks.gestureGeneration != g_hooks.generation) {
        g_hooks.gestureGeneration = g_hooks.generation;
        g_log.HealthLog("switcher session started generation=" + std::to_string(g_hooks.generation));
    }

    if (g_app.popupDelayMs <= 0) {
        ShowSessionOverlay(tStart, tEnum, tSort, perfQueue, foregroundWasObserved);
        return;
    }
    if (AltDown() && g_app.msgHwnd) {
        SetTimer(g_app.msgHwnd, kTimerRevealDelay, static_cast<UINT>(g_app.popupDelayMs), nullptr);
    }
    int64_t tReady = QpcNow();
    char buf[256];
    std::snprintf(buf, sizeof(buf),
                  "perf start fastPath=True enumUs=%lld sortUs=%lld readyUs=%lld apps=%zu queue=%u foregroundObserved=%s",
                  static_cast<long long>(QpcToUs(tEnum - tStart)),
                  static_cast<long long>(QpcToUs(tSort - tEnum)),
                  static_cast<long long>(QpcToUs(tReady - tStart)),
                  g_app.apps.size(), perfQueue, foregroundWasObserved ? "True" : "False");
    g_log.HealthLog(buf);
}

inline void MoveIndex(int delta) {
    if (g_app.apps.empty()) return;
    int64_t t0 = QpcNow();
    int n = static_cast<int>(g_app.apps.size());
    g_app.index = ((g_app.index + delta) % n + n) % n;
    int ps = logic::PageStartFor(g_app.index, n, g_app.layout.pageSize);
    if (!g_app.overlayRevealed) {
        g_app.pageStart = ps;
        ShowSessionOverlay();
    } else if (ps != g_app.pageStart) {
        g_app.pageStart = ps;
        RECT panelRc{g_app.layout.panelX, g_app.layout.panelY,
                     g_app.layout.panelX + g_app.layout.panelW,
                     g_app.layout.panelY + g_app.layout.panelH};
        UpdateHitTestSnapshot(panelRc, g_app.pageStart, g_app.layout, g_hooks.sessionSeq.load(std::memory_order_acquire));
        g_renderer.RegisterThumbnails(g_app.apps, g_app.layout, g_app.pageStart);
        g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                        g_app.sessionLight, g_app.sessionAccent);
    } else {
        int pageEnd = std::min(g_app.pageStart + g_app.layout.pageSize, n);
        g_renderer.MoveFocusRing(g_app.layout, g_app.pageStart, pageEnd, g_app.index);
    }
    int64_t dt = QpcNow() - t0;
    g_app.moveCount++;
    g_app.moveTotalTicks += dt;
    if (dt > g_app.moveMaxTicks) g_app.moveMaxTicks = dt;
}

inline bool WaitForForegroundLanding(HWND target) {
    g_renderer.HideOverlay(g_app.msgHwnd, &g_app.apps, true);
    int64_t t0 = QpcNow();
    int foreignRun = 0;
    while (QpcToMs(QpcNow() - t0) < 300) {
        Sleep(10);
        PumpMessagesOnce();
        HWND now = GetForegroundWindow();
        if (ForegroundIs(target)) return true;
        if (now && !IsOwnWindow(now)) {
            if (++foreignRun >= 3) break;
        } else {
            foreignRun = 0;
        }
    }
    return false;
}

inline void Cancel() {
    if (g_committing || !g_session) return;
    g_committing = true;
    EndSession();
    g_log.Log("cancel");
    g_committing = false;
    ReconcileForeground(true);
    if (g_exitRequested) PostAppMsg(WM_APP_EXIT);
}

inline void AbortSession() {
    if (g_committing) return;
    g_committing = true;
    EndSession();
    g_log.Log("session aborted: no windows left");
    g_committing = false;
    ReconcileForeground(true);
    if (g_exitRequested) PostAppMsg(WM_APP_EXIT);
}

inline void Commit() {
    if (g_committing || !g_session) return;
    if (g_app.apps.empty()) { Cancel(); return; }

    SetSessionActive(false);
    if (g_app.msgHwnd) KillTimer(g_app.msgHwnd, kTimerRevealDelay);
    g_committing = true;
    g_act.handoffLastReleaseTime = 0;
    g_act.handoffInterveningInput = false;
    bool armWatermark = false;

    AppEntry app = g_app.apps[static_cast<size_t>(g_app.index)];
    HWND sourceForDeferred = GetForegroundWindow();
    HWND historySource = g_app.sessionForeground;
    LASTINPUTINFO inputBefore{sizeof(inputBefore), 0};
    bool inputBeforeKnown = GetLastInputInfo(&inputBefore) != FALSE;
    HWND entryTarget = app.reprHwnd;
    HWND target = ResolveActivationTarget(entryTarget);

    if (ForegroundIs(target) && !IsIconic(target)) {
        CancelDeferredActivation();
        g_renderer.HideOverlay(g_app.msgHwnd, &g_app.apps, true);
        EndSession(false, true);
        HWND curNorm = NormalizeForeground(target);
        if (curNorm && historySource && curNorm != historySource) RememberActivation(historySource, curNorm);
        g_log.HealthLog("activation-trace result target=" + FormatHexPtr(target) + " skipped=already-foreground");
        FinishForegroundHandoff(false);
        return;
    }

    g_log.HealthLog("activation-trace commit target=" + FormatHexPtr(target) + " source=" + FormatHexPtr(sourceForDeferred) +
                    " index=" + std::to_string(g_app.index) + " count=" + std::to_string(g_app.apps.size()));

    int64_t tCommit0 = QpcNow();
    bool wasRevealed = g_app.overlayRevealed;
    g_renderer.HideOverlay(g_app.msgHwnd, &g_app.apps, true);
    int64_t tHideEnd = QpcNow();
    int64_t hideTicks = tHideEnd - tCommit0;

    bool singleHop = true;
    int64_t claimTicks = 0;
    bool ok = ForceForeground(target);
    bool deferred = g_act.lastActivationDeferred;

    if (!ok && !deferred && !g_act.shellActivationRequested &&
        wasRevealed && g_renderer.panelHwnd && IsWindow(g_renderer.panelHwnd)) {
        singleHop = false;
        int64_t tClaim0 = QpcNow();
        SyncInputSource(sourceForDeferred);
        ClaimForegroundForHandoff(g_renderer.panelHwnd);
        claimTicks = QpcNow() - tClaim0;
        ok = ForceForeground(target);
        deferred = g_act.lastActivationDeferred;
        g_renderer.HideOverlay(g_app.msgHwnd, &g_app.apps, true);
    }
    if (!ok && !deferred && !g_act.shellActivationRequested && IsWindow(entryTarget)) {
        HWND retryTarget = ResolveActivationTarget(entryTarget);
        if (retryTarget != target && IsWindow(retryTarget)) {
            target = retryTarget;
            ok = ForceForeground(target);
            deferred = g_act.lastActivationDeferred;
        }
    }

    int64_t tSwitchEnd = QpcNow();
    if (!ok && !deferred) ok = ForegroundIs(target);
    if (!ok && !deferred && !g_act.shellWakeAppId.empty()) {
        HWND landed = nullptr;
        if (UwpForegroundLanded(target, g_act.shellWakeAppId, landed)) {
            g_act.landedUwpFrame = landed;
            ok = true;
        }
    }
    if (!ok && !deferred && !g_act.shellActivationRequested) ok = WaitForForegroundLanding(target);
    int64_t tLandEnd = QpcNow();

    bool keepMouseHook = deferred && inputBeforeKnown && g_hooks.mouseHook.load(std::memory_order_acquire) != nullptr;
    EndSession(keepMouseHook, true);

    if (deferred) {
        if (IsOwnWindow(GetForegroundWindow()) && IsWindow(sourceForDeferred)) SetForegroundWindow(sourceForDeferred);
        if (keepMouseHook) QueueDeferredActivation(g_app.msgHwnd, target, sourceForDeferred, inputBefore.dwTime);
    }

    HWND fgAfter = GetForegroundWindow();
    if (!ok && !deferred && !g_act.shellActivationRequested && IsOwnWindow(fgAfter) && IsWindow(sourceForDeferred)) {
        SetForegroundWindow(sourceForDeferred);
    }
    HWND now = GetForegroundWindow();
    if (ok && !deferred) {
        HWND src = g_act.lastResolvedSource ? g_act.lastResolvedSource : historySource;
        HWND dst = g_act.landedUwpFrame ? g_act.landedUwpFrame : target;
        RememberActivation(src, dst);
        armWatermark = true;
    }

    int64_t switchTicks = (tSwitchEnd - tHideEnd) - claimTicks;
    int64_t landTicks = tLandEnd - tSwitchEnd;
    int64_t totalTicks = tLandEnd - tCommit0;
    char buf[384];
    std::snprintf(buf, sizeof(buf),
                  "activation-trace result target=%s foreground=%s ok=%s path=%s singleHop=%s "
                  "claimUs=%lld switchUs=%lld hideUs=%lld landUs=%lld totalUs=%lld",
                  FormatHexPtr(target).c_str(), FormatHexPtr(now).c_str(), ok ? "True" : "False",
                  g_act.lastFocusPath.c_str(), singleHop ? "True" : "False",
                  static_cast<long long>(QpcToUs(claimTicks)),
                  static_cast<long long>(QpcToUs(switchTicks)),
                  static_cast<long long>(QpcToUs(hideTicks)),
                  static_cast<long long>(QpcToUs(landTicks)),
                  static_cast<long long>(QpcToUs(totalTicks)));
    g_log.HealthLog(buf);

    if (!g_session && !g_act.deferredPending && !g_hooks.swallowMouseUp.load(std::memory_order_acquire)) UninstallMouseHook();
    FinishForegroundHandoff(armWatermark);
    if (g_act.pendingStart) {
        g_act.pendingStart = false;
        PostAppMsg(WM_APP_START, g_act.pendingReverse ? 1 : 0);
    }
    if (g_exitRequested) PostAppMsg(WM_APP_EXIT);
}

inline void RefreshEntries() {
    if (g_committing) return;
    auto fresh = EnumerateEntries(g_app.sessionForeground, g_app.sessionForegroundExe);
    if (fresh.empty()) { AbortSession(); return; }

    std::string selKey = (g_app.index >= 0 && g_app.index < static_cast<int>(g_app.apps.size()))
                             ? g_app.apps[static_cast<size_t>(g_app.index)].key
                             : std::string{};
    std::unordered_map<std::string, size_t> byKey;
    for (size_t i = 0; i < fresh.size(); i++) byKey[fresh[i].key] = i;

    std::vector<AppEntry> merged;
    merged.reserve(fresh.size());
    std::vector<bool> used(fresh.size(), false);
    for (auto& old : g_app.apps) {
        auto it = byKey.find(old.key);
        if (it == byKey.end()) continue;
        size_t fi = it->second;
        used[fi] = true;
        fresh[fi].icon = old.icon;
        merged.push_back(std::move(fresh[fi]));
    }
    for (size_t i = 0; i < fresh.size(); i++) {
        if (used[i]) continue;
        fresh[i].icon = g_icons.CachedIcon(fresh[i].exe, fresh[i].reprHwnd);
        merged.push_back(std::move(fresh[i]));
    }
    g_app.apps = std::move(merged);
    int idx = -1;
    if (!selKey.empty()) {
        for (int i = 0; i < static_cast<int>(g_app.apps.size()); i++) {
            if (g_app.apps[static_cast<size_t>(i)].key == selKey) { idx = i; break; }
        }
    }
    if (idx < 0) idx = g_app.apps.size() > 1 ? 1 : 0;
    g_app.index = idx;

    g_app.sessionLight = g_theme.LightTheme();
    g_app.sessionAccent = g_theme.AccentColor();
    logic::ComputeLayout(g_app.work, static_cast<int>(g_app.apps.size()), g_app.scale, g_app.layout);
    g_app.pageStart = logic::PageStartFor(g_app.index, static_cast<int>(g_app.apps.size()), g_app.layout.pageSize);
    bool alreadyVisible = g_renderer.panelHwnd && IsWindowVisible(g_renderer.panelHwnd);
    g_renderer.PreparePanel(g_app.layout, g_app.sessionLight, !alreadyVisible);
    RECT panelRc{g_app.layout.panelX, g_app.layout.panelY,
                 g_app.layout.panelX + g_app.layout.panelW,
                 g_app.layout.panelY + g_app.layout.panelH};
    UpdateHitTestSnapshot(panelRc, g_app.pageStart, g_app.layout, g_hooks.sessionSeq.load(std::memory_order_acquire));
    g_renderer.RegisterThumbnails(g_app.apps, g_app.layout, g_app.pageStart);
    if (!g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                         g_app.sessionLight, g_app.sessionAccent)) {
        g_log.HealthLog("overlay render retry after graphics reset");
        g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                        g_app.sessionLight, g_app.sessionAccent);
    }
    g_renderer.RevealOverlay(g_app.layout, g_app.sessionForeground);
}

inline void RefreshTick() {
    if (!g_session || g_committing || !g_app.overlayRevealed) return;
    g_renderer.ReassertTopmostIfBuried(g_app.layout, g_app.sessionForeground);
    for (const auto& e : g_app.apps) {
        if (!IsWindow(e.reprHwnd) || !IsWindowVisible(e.reprHwnd) || HasDisqualifyingCloak(e.reprHwnd)) {
            RefreshEntries();
            return;
        }
    }
}

inline void RequestExit() {
    g_exitRequested = true;
    ClearPendingForeground();
    PostAppMsg(WM_APP_EXIT);
}

inline void PerformExit() {
    if (g_committing) return;
    EndSession();
    if (g_app.msgHwnd) KillTimer(g_app.msgHwnd, kTimerHookHealth);
    if (g_app.trayAdded) {
        Shell_NotifyIconW(NIM_DELETE, &g_app.nid);
        g_app.trayAdded = false;
    }
    UninstallKeyboardHook();
    StopHookThread();
    PostQuitMessage(0);
}

inline void ShowTrayMenu() {
    HMENU menu = CreatePopupMenu();
    if (!menu) return;
    AppendMenuW(menu, MF_STRING | (g_act.enabled ? MF_CHECKED : 0), kMenuToggle, L"Enabled");
    AppendMenuW(menu, MF_STRING | (StartupEnabled() ? MF_CHECKED : 0), kMenuStartup, L"Start with Windows");
    AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(menu, MF_STRING | (g_app.updateBusy ? MF_GRAYED : 0), kMenuUpdate,
                g_app.updateBusy ? L"Checking for updates..." : L"Get updates...");
    AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(menu, MF_STRING, kMenuExit, L"Exit");

    POINT pt{};
    GetCursorPos(&pt);
    SetForegroundWindow(g_app.msgHwnd);
    UINT cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, g_app.msgHwnd, nullptr);
    DestroyMenu(menu);

    if (cmd == kMenuToggle) {
        g_act.enabled = !g_act.enabled;
        SaveEnabled(g_act.enabled);
        g_log.HealthLog(std::string("enabled=") + (g_act.enabled ? "True" : "False"));
        if (g_act.enabled) RequestHookRecovery("enabled by user");
    } else if (cmd == kMenuStartup) {
        bool install = !StartupEnabled();
        HRESULT hr = SetStartup(install);
        if (FAILED(hr)) {
            MessageBoxW(nullptr,
                        L"Unable to change the logon task. AppHopper must be running as administrator and the Task Scheduler service must be available.",
                        L"AppHopper", MB_OK | MB_ICONWARNING);
        }
    } else if (cmd == kMenuUpdate && !g_app.updateBusy) {
        g_app.updateBusy = true;
        updates::StartUpdateCheck(g_app.msgHwnd);
    } else if (cmd == kMenuExit) {
        RequestExit();
    }
}

inline void DispatchAppMsg(UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
        case WM_APP_START: {
            bool rev = (wp != 0);
            if (g_committing) { ReplayNativeTab(rev); break; }
            if (g_session) MoveIndex(rev ? -1 : 1);
            else {
                StartSession(rev);
                if (!g_session) { ReplayNativeTab(rev); break; }
            }
            if (g_session && !AltDown()) Commit();
            break;
        }
        case WM_APP_NEXT: if (g_session) MoveIndex(1); break;
        case WM_APP_PREV: if (g_session) MoveIndex(-1); break;
        case WM_APP_COMMIT: if (g_session) Commit(); break;
        case WM_APP_CANCEL: if (g_session) Cancel(); break;
        case WM_APP_EXIT: PerformExit(); break;
        case WM_APP_UNREGISTER_THUMBS: g_renderer.DrainPendingUnregisterThumbs(); break;
        case WM_APP_MOVE_ROW:
            if (g_session && !g_app.apps.empty()) {
                int cols = std::max(1, g_app.layout.cols);
                MoveIndex(static_cast<int>(static_cast<intptr_t>(wp)) < 0 ? -cols : cols);
            }
            break;
        case WM_APP_COMMITAT: {
            if (!g_session) break;
            uint32_t expectedSeq = g_hooks.sessionSeq.load(std::memory_order_acquire);
            if (lp != 0 && static_cast<uint32_t>(lp) != expectedSeq) break;
            int wanted = static_cast<int>(wp);
            if (wanted < 0 || wanted >= static_cast<int>(g_app.apps.size())) break;
            g_app.index = wanted;
            int commitPage = logic::PageStartFor(g_app.index, static_cast<int>(g_app.apps.size()), g_app.layout.pageSize);
            if (commitPage != g_app.pageStart) {
                g_app.pageStart = commitPage;
                g_renderer.RegisterThumbnails(g_app.apps, g_app.layout, g_app.pageStart);
                g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                                g_app.sessionLight, g_app.sessionAccent);
            } else {
                int pageEnd = std::min(g_app.pageStart + g_app.layout.pageSize, static_cast<int>(g_app.apps.size()));
                g_renderer.MoveFocusRing(g_app.layout, g_app.pageStart, pageEnd, g_app.index);
            }
            Commit();
            break;
        }
    }
}

inline LRESULT CALLBACK MsgWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg >= WM_APP_START && msg <= WM_APP_LAST) {
        DispatchAppMsg(msg, wp, lp);
        return 0;
    }
    if (g_app.taskbarCreatedMsg != 0 && msg == g_app.taskbarCreatedMsg) {
        HandleShellRestart("TaskbarCreated");
        return 0;
    }
    switch (msg) {
        case WM_WTSSESSION_CHANGE:
            g_windowStateEpoch++;
            g_renderer.InvalidateCache();
            RequestHookRecovery("session change " + std::to_string(static_cast<int>(wp)));
            ReconcileForeground(true);
            return 0;
        case WM_DISPLAYCHANGE:
            g_windowStateEpoch++;
            g_renderer.InvalidateCache();
            RequestHookRecovery("display change");
            ReconcileForeground(true);
            return 0;
        case WM_POWERBROADCAST:
            if (wp == PBT_APMRESUMEAUTOMATIC || wp == PBT_APMRESUMESUSPEND) {
                g_windowStateEpoch++;
                g_renderer.InvalidateCache();
                RequestHookRecovery("resume");
                ReconcileForeground(true);
            }
            return 0;
        case WM_SETTINGCHANGE:
        case WM_DWMCOLORIZATIONCOLORCHANGED:
            g_theme.Invalidate();
            g_renderer.InvalidateCache();
            return 0;
        case WM_APP_TRAY:
            if (lp == WM_RBUTTONUP || lp == WM_CONTEXTMENU) ShowTrayMenu();
            return 0;
        case WM_APP_ICON_READY: {
            std::unique_ptr<IconReadyResult> res(reinterpret_cast<IconReadyResult*>(lp));
            if (!res) return 0;
            g_icons.pending.erase(res->exe);
            if (!res->hIcon) return 0;
            auto it = g_icons.cache.find(res->exe);
            bool isNew = (it == g_icons.cache.end());
            if (!isNew && it->second && it->second != g_icons.fallbackIcon) {
                DestroyIcon(it->second);
            }
            g_icons.cache[res->exe] = res->hIcon;
            if (isNew) {
                g_icons.order.push_back(res->exe);
                std::vector<std::wstring> active;
                for (const auto& e : g_app.apps) active.push_back(e.exe);
                g_icons.Trim(active);
            }
            bool changed = false;
            for (auto& e : g_app.apps) {
                if (EqualsOrdinalIgnoreCase(e.exe, res->exe)) { e.icon = res->hIcon; changed = true; }
            }
            if (changed && g_session && !g_committing && g_app.overlayRevealed) {
                SetTimer(hwnd, kTimerIconRefresh, 50, nullptr);
            }
            return 0;
        }
        case WM_APP_DEFERRED_DONE: {
            std::unique_ptr<DeferredActivationRequest> req(reinterpret_cast<DeferredActivationRequest*>(lp));
            if (!req) return 0;
            LONG ticket = static_cast<LONG>(wp);
            if (!g_act.deferredPending || InterlockedCompareExchange(&g_act.deferredGeneration, 0, 0) != ticket ||
                g_session || g_committing || !g_act.enabled || g_exitRequested ||
                GetForegroundWindow() != req->source) {
                if (InterlockedCompareExchange(&g_act.deferredGeneration, 0, 0) == ticket) CancelDeferredActivation();
                return 0;
            }
            CancelDeferredActivation();
            g_committing = true;
            bool ok = ForceForeground(req->target);
            if (ok) {
                HWND src = g_act.lastResolvedSource ? g_act.lastResolvedSource : req->source;
                HWND dst = g_act.landedUwpFrame ? g_act.landedUwpFrame : req->target;
                RememberActivation(src, dst);
            }
            FinishForegroundHandoff(ok);
            if (g_act.pendingStart) {
                g_act.pendingStart = false;
                PostAppMsg(WM_APP_START, g_act.pendingReverse ? 1 : 0);
            }
            return 0;
        }
        case WM_APP_UPDATE_CHECK_DONE: {
            std::unique_ptr<updates::Release> rel(reinterpret_cast<updates::Release*>(lp));
            if (g_exitRequested) return 0;
            if (wp == 0 || !rel) {
                g_app.updateBusy = false;
                MessageBoxW(nullptr, L"Unable to check for updates.", L"AppHopper", MB_OK | MB_ICONWARNING);
                return 0;
            }
            updates::Version curVer{};
            updates::ParseVersion(WideToUtf8(kAppVersion), curVer);
            if (rel->version <= curVer) {
                g_app.updateBusy = false;
                std::wstring msg = std::wstring(L"You are already running the latest version (") + kAppVersion + L").";
                MessageBoxW(nullptr, msg.c_str(), L"AppHopper", MB_OK | MB_ICONINFORMATION);
                return 0;
            }
            std::wstring prompt = L"AppHopper " + Utf8ToWide(rel->tag) + L" is available.\nDownload, replace this executable and restart now?";
            if (MessageBoxW(nullptr, prompt.c_str(), L"AppHopper", MB_YESNO | MB_ICONQUESTION) != IDYES) {
                g_app.updateBusy = false;
                return 0;
            }
            updates::StartUpdateDownload(hwnd, *rel, ExecutablePath());
            return 0;
        }
        case WM_APP_UPDATE_PREPARE_DONE:
            g_app.updateBusy = false;
            if (wp != 0) RequestExit();
            else MessageBoxW(nullptr, L"The update was not installed. AppHopper is still running.", L"AppHopper", MB_OK | MB_ICONWARNING);
            return 0;
        case WM_TIMER:
            switch (wp) {
                case kTimerSessionWatchdog:
                    if (g_session && !AltDown()) Commit();
                    break;
                case kTimerHookHealth:
                    CheckShellRestarted();
                    ReconcileForeground();
                    HookHealthTick(QpcToMs(QpcNow()));
                    UpdateHookHealthTimerInterval();
                    break;
                case kTimerLiveRefresh:
                    RefreshTick();
                    break;
                case kTimerRevealDelay:
                    KillTimer(hwnd, kTimerRevealDelay);
                    if (g_session && !g_app.overlayRevealed && !g_committing) ShowSessionOverlay();
                    break;
                case kTimerIconRefresh:
                    KillTimer(hwnd, kTimerIconRefresh);
                    if (g_session && !g_committing && g_app.overlayRevealed) {
                        g_renderer.RenderFullVisualTree(g_app.apps, g_app.layout, g_app.pageStart, g_app.index,
                                                        g_app.sessionLight, g_app.sessionAccent);
                    }
                    break;
                case kTimerUpdateSignal:
                    KillTimer(hwnd, kTimerUpdateSignal);
                    if (!g_app.updateSignal.empty()) updates::SignalStarted(g_app.updateSignal);
                    break;
                case kTimerWarmup: {
                    KillTimer(hwnd, kTimerWarmup);
                    if (!g_exitRequested && !g_session && !g_committing) {
                        InitVirtualDesktopManager();
                        MigrateStartup();
                        auto entries = EnumerateEntries(nullptr, {});
                        for (const auto& e : entries) g_icons.CachedIcon(e.exe, e.reprHwnd);
                    }
                    break;
                }
                case kTimerFirstPump:
                    KillTimer(hwnd, kTimerFirstPump);
                    g_log.HealthLog("startup message pump running at " + std::to_string(QpcToMs(QpcNow() - g_app.startupQpc)) + "ms");
                    break;
                case kTimerTrayRetry:
                    KillTimer(hwnd, kTimerTrayRetry);
                    if (!g_exitRequested && !g_app.trayAdded && g_app.nid.hWnd) {
                        EnsureTrayIcon(false, "tray retry");
                    }
                    break;
                case kTimerForegroundRecheck:
                    OnForegroundRecheckTimer();
                    break;
            }
            return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

inline bool CreateMessageWindow(HINSTANCE hInst) {
    static const wchar_t* kMsgClass = L"AppHopperMsgWnd";
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = MsgWndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = kMsgClass;
    RegisterClassExW(&wc);
    g_app.msgHwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, kMsgClass, L"", WS_POPUP,
                                    0, 0, 0, 0, nullptr, nullptr, hInst, nullptr);
    g_hooks.msgHwnd.store(g_app.msgHwnd, std::memory_order_release);
    g_app.taskbarCreatedMsg = RegisterWindowMessageW(L"TaskbarCreated");
    if (g_app.msgHwnd && g_app.taskbarCreatedMsg != 0) {
        ChangeWindowMessageFilterEx(g_app.msgHwnd, g_app.taskbarCreatedMsg, MSGFLT_ALLOW, nullptr);
    }
    g_foregroundRecheckTimerControl = [](bool arm, UINT delayMs) {
        if (!g_app.msgHwnd || !IsWindow(g_app.msgHwnd)) return;
        if (arm) SetTimer(g_app.msgHwnd, kTimerForegroundRecheck, delayMs, nullptr);
        else KillTimer(g_app.msgHwnd, kTimerForegroundRecheck);
    };
    return g_app.msgHwnd != nullptr;
}

} // namespace apphopper
