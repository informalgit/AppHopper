#pragma once

#include "mru.hpp"

namespace apphopper {

inline INPUT KeyInput(WORD vk, bool up, ULONG_PTR extra = kReplayInputTag) {
    INPUT in{};
    in.type = INPUT_KEYBOARD;
    in.ki.wVk = vk;
    in.ki.dwFlags = up ? KEYEVENTF_KEYUP : 0;
    in.ki.dwExtraInfo = extra;
    return in;
}

inline void PumpMessagesOnce() {
    MSG msg;
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}

inline bool WaitForForegroundNotification(HWND hwnd, DWORD timeoutMs) {
    DWORD_PTR unused = 0;
    return SendMessageTimeoutW(hwnd, WM_NULL, 0, 0, SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, timeoutMs, &unused) != 0;
}

inline bool ForegroundIs(HWND hwnd) {
    HWND now = GetForegroundWindow();
    if (!now) return false;
    if (now == hwnd) return IsWindowEnabled(hwnd) != FALSE;
    HWND root = OwnerChainRoot(hwnd);
    if (root != hwnd && !IsWindowEnabled(root)) return false;
    return RepresentativeOf(now) == hwnd || RepresentativeOf(hwnd) == now;
}

inline HWND ResolveActivationTarget(HWND hwnd) {
    if (!IsWindow(hwnd) || IsWindowEnabled(hwnd)) return hwnd;
    HWND root = OwnerChainRoot(hwnd);
    HWND current = root ? root : hwnd;
    for (int hops = 0; hops < 32; hops++) {
        HWND popup = GetLastActivePopup(current);
        if (!popup || popup == current || !IsWindow(popup) || OwnerChainRoot(popup) != root) break;
        if (IsWindowVisible(popup) && IsWindowEnabled(popup)) return popup;
        current = popup;
    }
    return hwnd;
}

inline DWORD InputQueueThread(HWND foreground) {
    HWND queue = foreground;
    if (foreground && ClassNameOf(foreground) == kClassAppFrame) {
        HWND core = UwpCoreWindowOf(foreground);
        if (core && IsWindow(core)) queue = core;
    }
    return queue ? GetWindowThreadProcessId(queue, nullptr) : 0;
}

inline bool IsExplorerExePath(const std::wstring& exePath) {
    return !exePath.empty() && EqualsOrdinalIgnoreCase(FileNameOf(exePath), L"explorer.exe");
}

inline bool IsExplorerProcessWindow(HWND hwnd) {
    if (!hwnd) return false;
    if (IsShellDesktopOrTaskbar(hwnd)) return true;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid == 0) return false;
    return IsExplorerExePath(ExePathOfPidCached(pid, false));
}

inline const char* ThreadAttachBypassReason(HWND hwnd) {
    if (!hwnd) return nullptr;
    if (IsHungAppWindow(hwnd) != FALSE) return "hung";
    if (IsExplorerProcessWindow(hwnd)) return "explorer.exe";
    return nullptr;
}

inline bool IsProtectedShellSurface(HWND hwnd) {
    if (!hwnd) return false;
    if (ClassNameOf(hwnd) != kClassCoreWindow) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid == 0) return false;
    std::wstring exe = ExePathOfPidCached(pid, false);
    std::wstring name = FileNameWithoutExt(exe);
    return EqualsOrdinalIgnoreCase(name, L"ShellExperienceHost")
        || EqualsOrdinalIgnoreCase(name, L"StartMenuExperienceHost")
        || EqualsOrdinalIgnoreCase(name, L"SearchHost");
}

inline bool DismissProtectedSource(HWND& source, DWORD& fgThread) {
    if (!IsProtectedShellSurface(source)) return false;
    INPUT inputs[2] = {KeyInput(VK_ESCAPE, false), KeyInput(VK_ESCAPE, true)};
    UINT sent = SendInput(2, inputs, sizeof(INPUT));
    if (sent != 2) {
        if (sent == 1) {
            INPUT rel = KeyInput(VK_ESCAPE, true);
            SendInput(1, &rel, sizeof(INPUT));
        }
        g_log.HealthLog("activation-trace shell dismiss input failed sent=" + std::to_string(sent));
        return false;
    }
    for (int waited = 0; waited < 600; waited += 10) {
        Sleep(10);
        PumpMessagesOnce();
        HWND now = GetForegroundWindow();
        if (now != source && !IsProtectedShellSurface(now)) break;
    }
    source = GetForegroundWindow();
    fgThread = InputQueueThread(source);
    return source != nullptr && !IsProtectedShellSurface(source);
}

inline void SyncInputSource(HWND source) {
    if (!source) return;
    HWND inputSource = source;
    if (ClassNameOf(source) == kClassAppFrame) {
        HWND core = UwpCoreWindowOf(source);
        if (core) inputSource = core;
    }
    WaitForForegroundNotification(inputSource, 50);
}

inline bool StakeInputClaim() {
    INPUT inputs[2] = {KeyInput(VK_F24, false), KeyInput(VK_F24, true)};
    return SendInput(2, inputs, sizeof(INPUT)) == 2;
}

struct ActivationState {
    bool lastActivationDeferred = false;
    bool shellActivationRequested = false;
    std::wstring shellWakeAppId;
    HWND landedUwpFrame = nullptr;
    HWND lastActivationFocus = nullptr;
    std::string lastPostFocus = "?";
    bool skippedFrameFocus = false;
    HWND lastResolvedSource = nullptr;
    std::string lastFocusPath = "?";

    std::atomic<bool> deferredPending{false};
    LONG deferredGeneration = 0;
    std::atomic<uint32_t> deferredLastReleaseTime{0};
    std::atomic<uint32_t> handoffLastReleaseTime{0};
    std::atomic<bool> handoffInterveningInput{false};
    std::atomic<bool> enabled{true};
    // Zero means empty. Keep direction and event tick together across threads.
    std::atomic<uint64_t> pendingTab{0};
};

inline ActivationState g_act;

inline bool TryRequestUwpActivation(HWND target, std::wstring& appIdOut) {
    appIdOut = UwpAppId(target);
    if (appIdOut.empty()) return false;
    struct Ctx {
        HWND target;
        const std::wstring* requestedId;
        bool ambiguous = false;
    } ctx{target, &appIdOut};
    EnumWindows([](HWND w, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        if (w == c->target || !IsWindowVisible(w)) return TRUE;
        if (ClassNameOf(w) != kClassAppFrame || IsCloaked(w) || !OnCurrentDesktop(w, true)) return TRUE;
        if (!EqualsOrdinalIgnoreCase(*c->requestedId, UwpAppId(w))) return TRUE;
        c->ambiguous = true;
        return FALSE;
    }, reinterpret_cast<LPARAM>(&ctx));
    if (ctx.ambiguous) return false;

    ComPtr<IApplicationActivationManager> mgr;
    HRESULT hr = CoCreateInstance(CLSID_ApplicationActivationManager, nullptr, CLSCTX_LOCAL_SERVER,
                                  IID_IApplicationActivationManager, mgr.PutVoid());
    if (FAILED(hr) || !mgr) {
        char buf[64];
        std::snprintf(buf, sizeof(buf), "activation-trace shell wake failed hr=0x%08lX", static_cast<unsigned long>(hr));
        g_log.HealthLog(buf);
        return false;
    }
    DWORD pid = 0;
    hr = mgr->ActivateApplication(appIdOut.c_str(), nullptr, AO_NONE, &pid);
    char buf[64];
    std::snprintf(buf, sizeof(buf), "activation-trace shell wake hr=0x%08lX", static_cast<unsigned long>(hr));
    g_log.HealthLog(buf);
    return SUCCEEDED(hr);
}

inline bool UwpForegroundLanded(HWND target, const std::wstring& appId, HWND& landedFrame) {
    if (ForegroundIs(target)) { landedFrame = target; return true; }
    HWND now = GetForegroundWindow();
    if (now && !IsOwnWindow(now)) {
        HWND frame = NormalizeForeground(now);
        if (frame && EqualsOrdinalIgnoreCase(appId, UwpAppId(frame))) {
            landedFrame = frame;
            return true;
        }
    }
    landedFrame = nullptr;
    return false;
}

inline bool TryWakeUwp(HWND target) {
    std::wstring appId;
    if (!TryRequestUwpActivation(target, appId)) return false;
    g_act.shellActivationRequested = true;
    g_act.shellWakeAppId = appId;
    g_act.lastFocusPath = "uwp-shell";
    int64_t t0 = QpcNow();
    for (;;) {
        HWND landed = nullptr;
        if (UwpForegroundLanded(target, appId, landed)) {
            g_act.landedUwpFrame = landed;
            return true;
        }
        int64_t remaining = 600 - QpcToMs(QpcNow() - t0);
        if (remaining <= 0) {
            if (UwpForegroundLanded(target, appId, landed)) { g_act.landedUwpFrame = landed; return true; }
            return false;
        }
        DWORD res = MsgWaitForMultipleObjectsEx(0, nullptr, static_cast<DWORD>(remaining), QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        if (res != WAIT_OBJECT_0) {
            if (UwpForegroundLanded(target, appId, landed)) { g_act.landedUwpFrame = landed; return true; }
            return false;
        }
        PumpMessagesOnce();
    }
}

inline bool ClaimForegroundForHandoff(HWND panelHwnd) {
    if (!panelHwnd || !IsWindow(panelHwnd)) return false;
    BOOL requested = SetForegroundWindow(panelHwnd);
    bool claimed = (GetForegroundWindow() == panelHwnd);
    if (!claimed) {
        HWND sourceHwnd = GetForegroundWindow();
        const char* bypass = ThreadAttachBypassReason(sourceHwnd);
        if (bypass) {
            g_log.HealthLog(std::string("activation-trace panel claim bypassing AttachThreadInput reason=") + bypass);
            g_log.Log(std::string("  attach skipped (panel claim: ") + bypass + ")");
        } else {
            DWORD current = GetCurrentThreadId();
            DWORD source = InputQueueThread(sourceHwnd);
            bool attached = (source != 0 && source != current && AttachThreadInput(current, source, TRUE));
            if (attached) {
                requested = SetForegroundWindow(panelHwnd);
                claimed = (GetForegroundWindow() == panelHwnd);
                AttachThreadInput(current, source, FALSE);
            }
        }
    }
    bool staked = false;
    if (!claimed) {
        staked = StakeInputClaim();
        requested = SetForegroundWindow(panelHwnd);
        claimed = (GetForegroundWindow() == panelHwnd);
    }
    g_log.HealthLog(std::string("activation-trace panel claim requested=") + (requested ? "True" : "False") +
                    " claimed=" + (claimed ? "True" : "False") + " staked=" + (staked ? "True" : "False"));
    return claimed;
}

inline bool ForceForeground(HWND hwnd) {
    g_act.lastActivationDeferred = false;
    g_act.shellActivationRequested = false;
    g_act.shellWakeAppId.clear();
    g_act.landedUwpFrame = nullptr;
    g_act.lastActivationFocus = nullptr;
    g_act.lastPostFocus = "?";
    g_act.skippedFrameFocus = false;
    g_act.lastResolvedSource = nullptr;
    g_act.lastFocusPath = "?";
    if (!IsWindow(hwnd)) return false;
    if (ForegroundIs(hwnd)) return true;
    int64_t t0 = QpcNow();

    if (IsIconic(hwnd)) {
        ShowWindowAsync(hwnd, SW_RESTORE);
        for (int waited = 0; waited < 40 && IsIconic(hwnd); waited += 2) {
            Sleep(2);
            PumpMessagesOnce();
        }
        g_log.Log("  activation restore waited=" + std::to_string(QpcToMs(QpcNow() - t0)) +
                  "ms iconic=" + (IsIconic(hwnd) ? "True" : "False"));
    }

    HWND source = GetForegroundWindow();
    DWORD fgThread = InputQueueThread(source);
    DWORD myThread = GetCurrentThreadId();
    DWORD targetThread = GetWindowThreadProcessId(hwnd, nullptr);
    HWND focus = hwnd;
    bool isUwpFrame = (ClassNameOf(hwnd) == kClassAppFrame);
    bool wakeAttempted = false;
    if (isUwpFrame && IsCloaked(hwnd)) {
        wakeAttempted = true;
        if (TryWakeUwp(hwnd)) return true;
        if (g_act.shellActivationRequested && (!IsWindow(hwnd) || IsCloaked(hwnd))) return false;
    }
    if (IsHungAppWindow(hwnd) && targetThread != 0 && IsWindow(hwnd)) {
        if (isUwpFrame && !wakeAttempted) {
            wakeAttempted = true;
            if (TryWakeUwp(hwnd)) return true;
            if (g_act.shellActivationRequested) return false;
        }
        g_act.lastActivationDeferred = true;
        g_act.lastFocusPath = "deferred-unresponsive";
        return false;
    }

    g_act.lastActivationFocus = focus;
    g_act.skippedFrameFocus = true;
    g_act.lastFocusPath = "direct-sfw";
    BringWindowToTop(hwnd);
    BOOL directReq = SetForegroundWindow(hwnd);
    if (ForegroundIs(hwnd)) {
        char buf[128];
        std::snprintf(buf, sizeof(buf), "activation-trace first request=%s sourceJoined=False queue=0x%lX",
                      directReq ? "True" : "False", static_cast<unsigned long>(fgThread));
        g_log.HealthLog(buf);
        g_act.lastPostFocus = "not-read";
        g_log.Log("  force-fg " + FormatHexPtr(hwnd) + " ok direct after " + std::to_string(QpcToMs(QpcNow() - t0)) + "ms");
        return true;
    }
    if (StakeInputClaim()) {
        BringWindowToTop(hwnd);
        BOOL stakeReq = SetForegroundWindow(hwnd);
        if (ForegroundIs(hwnd)) {
            g_act.lastFocusPath = "direct-stake";
            char buf[128];
            std::snprintf(buf, sizeof(buf), "activation-trace first request=%s sourceJoined=False queue=0x%lX",
                          stakeReq ? "True" : "False", static_cast<unsigned long>(fgThread));
            g_log.HealthLog(buf);
            g_act.lastPostFocus = "not-read";
            g_log.Log("  force-fg " + FormatHexPtr(hwnd) + " ok stake after " + std::to_string(QpcToMs(QpcNow() - t0)) + "ms");
            return true;
        }
    }

    const char* sourceBypass = ThreadAttachBypassReason(source);
    bool joined = (!sourceBypass && fgThread != 0 && fgThread != myThread);
    if (sourceBypass) {
        g_log.HealthLog(std::string("activation-trace source bypassing AttachThreadInput reason=") + sourceBypass);
        g_log.Log(std::string("  attach skipped (source: ") + sourceBypass + ")");
        StakeInputClaim();
    } else if (joined && !AttachThreadInput(myThread, fgThread, TRUE)) {
        joined = false;
        DWORD attachErr = GetLastError();
        g_log.HealthLog("activation-trace source attach failed error=" + std::to_string(attachErr));
        g_log.Log("  activation attach failed err=" + std::to_string(attachErr));
        if (attachErr == ERROR_ACCESS_DENIED && DismissProtectedSource(source, fgThread)) {
            g_act.lastResolvedSource = source;
            const char* resolvedBypass = ThreadAttachBypassReason(source);
            if (resolvedBypass) {
                joined = false;
                g_log.HealthLog("activation-trace shell source dismissed source=" + FormatHexPtr(source) +
                                " joined=False skipped=" + resolvedBypass);
                g_log.Log(std::string("  attach skipped (dismissed source: ") + resolvedBypass + ")");
                StakeInputClaim();
            } else {
                joined = (fgThread != 0 && fgThread != myThread && AttachThreadInput(myThread, fgThread, TRUE));
                g_log.HealthLog("activation-trace shell source dismissed source=" + FormatHexPtr(source) +
                                " joined=" + (joined ? "True" : "False"));
            }
        }
    }
    g_act.skippedFrameFocus = true;
    g_act.lastFocusPath = "skip-frame";
    BringWindowToTop(hwnd);
    BOOL requested = SetForegroundWindow(hwnd);
    {
        char buf[128];
        std::snprintf(buf, sizeof(buf), "activation-trace first request=%s sourceJoined=%s queue=0x%lX",
                      requested ? "True" : "False", joined ? "True" : "False", static_cast<unsigned long>(fgThread));
        g_log.HealthLog(buf);
    }
    if (joined) AttachThreadInput(myThread, fgThread, FALSE);

    if (ForegroundIs(hwnd)) {
        g_act.lastPostFocus = "not-read";
        g_log.Log("  force-fg " + FormatHexPtr(hwnd) + " ok after " + std::to_string(QpcToMs(QpcNow() - t0)) + "ms postFocus=not-read");
        return true;
    }

    if (!WaitForForegroundNotification(hwnd, 50) && targetThread != 0 && IsWindow(hwnd)) {
        if (isUwpFrame && !wakeAttempted) {
            wakeAttempted = true;
            if (TryWakeUwp(hwnd)) return true;
            if (g_act.shellActivationRequested) return false;
        }
        g_act.lastActivationDeferred = true;
        g_act.lastFocusPath = "deferred-unresponsive";
        return false;
    }

    DWORD targetQueue = targetThread ? InputQueueThread(hwnd) : 0;
    if (!ForegroundIs(hwnd) && targetQueue != 0 && targetQueue != myThread) {
        const char* targetBypass = ThreadAttachBypassReason(hwnd);
        if (targetBypass) {
            g_log.HealthLog(std::string("activation-trace target bypassing AttachThreadInput reason=") + targetBypass);
            g_log.Log(std::string("  attach skipped (target: ") + targetBypass + ")");
        } else {
            bool targetJoined = AttachThreadInput(myThread, targetQueue, TRUE) != FALSE;
            if (!targetJoined) {
                DWORD err = GetLastError();
                g_log.HealthLog("activation-trace target attach failed error=" + std::to_string(err));
                g_log.Log("  activation target attach failed err=" + std::to_string(err));
            }
            g_act.lastFocusPath = "target-attach-retry";
            g_log.Log("  switch refused without joining the target queue; retrying joined");
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            if (targetJoined) AttachThreadInput(myThread, targetQueue, FALSE);
        }
    }

    int64_t elapsedMs = QpcToMs(QpcNow() - t0);
    if (!ForegroundIs(hwnd) && elapsedMs < 200) {
        DWORD remaining = static_cast<DWORD>(std::max<int64_t>(1, 200 - elapsedMs));
        WaitForForegroundNotification(hwnd, remaining);
    }
    PumpMessagesOnce();

    if (!ForegroundIs(hwnd) && g_act.skippedFrameFocus) {
        g_act.skippedFrameFocus = false;
        g_act.lastFocusPath = "retry-frame";
        g_log.Log("  force-fg retry after a refused hand-over (frame focus unavailable; retrying SFW)");
        SetFocus(focus);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        elapsedMs = QpcToMs(QpcNow() - t0);
        if (!ForegroundIs(hwnd) && elapsedMs < 400) {
            DWORD remaining = static_cast<DWORD>(std::max<int64_t>(1, 400 - elapsedMs));
            WaitForForegroundNotification(hwnd, remaining);
        }
        PumpMessagesOnce();
    }

    if (isUwpFrame && !wakeAttempted && !ForegroundIs(hwnd)) {
        wakeAttempted = true;
        if (TryWakeUwp(hwnd)) return true;
        if (!IsWindow(hwnd) || IsCloaked(hwnd)) return false;
    }

    if (!ForegroundIs(hwnd)) {
        bool staked = StakeInputClaim();
        g_act.lastFocusPath = "stake-input";
        g_log.HealthLog(std::string("activation-trace stake input sent=") + (staked ? "True" : "False"));
        g_log.Log("  force-fg claiming the input lock after a refused hand-over");
        if (staked) {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            elapsedMs = QpcToMs(QpcNow() - t0);
            if (!ForegroundIs(hwnd) && elapsedMs < 500) {
                DWORD remaining = static_cast<DWORD>(std::max<int64_t>(1, 500 - elapsedMs));
                WaitForForegroundNotification(hwnd, remaining);
            }
            PumpMessagesOnce();
        }
    }

    if (ForegroundIs(hwnd)) {
        g_act.lastPostFocus = "not-read";
        g_log.Log("  force-fg " + FormatHexPtr(hwnd) + " ok after " + std::to_string(QpcToMs(QpcNow() - t0)) + "ms postFocus=not-read");
        return true;
    }
    HWND stuck = GetForegroundWindow();
    g_log.Log("  force-fg " + FormatHexPtr(hwnd) + " FAILED, fg stuck at " + FormatHexPtr(stuck) +
              " [" + WideToUtf8(ClassNameOf(stuck)) + "] \"" + g_log.LogText(GetWindowTitle(stuck)) + "\" after " +
              std::to_string(QpcToMs(QpcNow() - t0)) + "ms");
    return false;
}

// Deferred activation worker
struct DeferredActivationRequest {
    HWND msgHwnd = nullptr;
    HWND target = nullptr;
    HWND source = nullptr;
    DWORD pid = 0;
    DWORD tid = 0;
    uint64_t started = 0;
    uint32_t inputTime = 0;
    LONG ticket = 0;
};

inline bool DeferredIdentity(HWND hwnd, DWORD& pid, DWORD& tid, uint64_t& started) {
    pid = 0; tid = 0; started = 0;
    if (!hwnd || !IsWindow(hwnd)) return false;
    tid = GetWindowThreadProcessId(hwnd, &pid);
    if (pid == 0 || tid == 0) return false;
    HandleGuard h(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
    if (!h.Valid()) return false;
    FILETIME ftC{}, ftE{}, ftK{}, ftU{};
    if (!GetProcessTimes(h.h, &ftC, &ftE, &ftK, &ftU)) return false;
    started = (static_cast<uint64_t>(ftC.dwHighDateTime) << 32) | ftC.dwLowDateTime;
    return true;
}

inline void CancelDeferredActivation() {
    if (!g_act.deferredPending.exchange(false)) return;
    InterlockedIncrement(&g_act.deferredGeneration);
}

inline DWORD WINAPI DeferredWorkerProc(LPVOID param) {
    std::unique_ptr<DeferredActivationRequest> req(static_cast<DeferredActivationRequest*>(param));
    bool ready = false;
    int64_t t0 = QpcNow();
    while (QpcToMs(QpcNow() - t0) < 5000) {
        if (!g_act.deferredPending || InterlockedCompareExchange(&g_act.deferredGeneration, 0, 0) != req->ticket) break;
        DWORD p2 = 0, t2 = 0;
        uint64_t s2 = 0;
        if (!DeferredIdentity(req->target, p2, t2, s2) || p2 != req->pid || t2 != req->tid || s2 != req->started) break;
        if (WaitForForegroundNotification(req->target, 50)) { ready = true; break; }
        Sleep(20);
    }
    if (!ready) {
        if (InterlockedCompareExchange(&g_act.deferredGeneration, 0, 0) == req->ticket && g_act.deferredPending) {
            g_act.deferredPending = false;
            g_log.HealthLog("activation-deferred timed-out ticket=" + std::to_string(req->ticket));
        }
        return 0;
    }
    if (PostMessageW(req->msgHwnd, WM_APP_DEFERRED_DONE, static_cast<WPARAM>(req->ticket),
                     reinterpret_cast<LPARAM>(req.release()))) {
        return 0;
    }
    return 0;
}

inline void QueueDeferredActivation(HWND msgHwnd, HWND target, HWND source, uint32_t inputTime) {
    DWORD pid = 0, tid = 0;
    uint64_t started = 0;
    if (!DeferredIdentity(target, pid, tid, started)) {
        g_log.HealthLog("activation-deferred rejected=identity");
        return;
    }
    LONG ticket = InterlockedIncrement(&g_act.deferredGeneration);
    g_act.deferredPending = true;
    g_act.deferredLastReleaseTime = 0;
    auto* req = new DeferredActivationRequest{msgHwnd, target, source, pid, tid, started, inputTime, ticket};
    g_log.HealthLog("activation-deferred queued target=" + FormatHexPtr(target) + " ticket=" + std::to_string(ticket));
    HandleGuard th(CreateThread(nullptr, 0, DeferredWorkerProc, req, 0, nullptr));
    if (!th.Valid()) {
        delete req;
        CancelDeferredActivation();
        g_log.HealthLog("activation-deferred rejected=worker ticket=" + std::to_string(ticket));
    }
}

} // namespace apphopper
