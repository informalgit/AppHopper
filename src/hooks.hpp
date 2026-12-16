#pragma once

#include "activation.hpp"
#include "logic.hpp"

namespace apphopper {

inline constexpr int kHookProbeTimeoutMs = 1500;
inline constexpr int kHookProbeIntervalMs = 2000;
inline constexpr int64_t kHookRecoveryKeysBlockMs = 2000;

inline constexpr UINT WM_HOOK_INSTALL_KB = WM_USER + 101;
inline constexpr UINT WM_HOOK_UNINSTALL_KB = WM_USER + 102;
inline constexpr UINT WM_HOOK_INSTALL_MOUSE = WM_USER + 103;
inline constexpr UINT WM_HOOK_UNINSTALL_MOUSE = WM_USER + 104;

struct HookState {
    HANDLE threadHandle = nullptr;
    DWORD threadId = 0;
    HANDLE readyEvent = nullptr;
    HANDLE cmdEvent = nullptr;
    std::atomic<bool> cmdSuccess{false};

    std::atomic<HHOOK> kbHook{nullptr};
    std::atomic<HHOOK> mouseHook{nullptr};
    std::atomic<HWND> msgHwnd{nullptr};

    // Hook-thread-only keyboard/mouse tracking state
    bool tabHookDown = false;
    bool tabPassedDown = false;
    bool altMenuMasked = false;
    std::atomic<uint32_t> navKeysDownMask{0};
    std::atomic<bool> swallowMouseUp{false};
    uint32_t swallowMouseUpAt = 0;

    std::atomic<uint32_t> hookEventTime{0};
    std::atomic<ULONG_PTR> probeTag{0};
    std::atomic<bool> probeSeen{false};
    int64_t probeSentAt = -1;
    int64_t nextProbeAt = 0;
    int64_t keysDownSince = 0;
    uint32_t lastCheckedInputTime = 0;
    std::atomic<uint32_t> lastProbeInputTime{0};
    std::string recoveryReason;
    bool awaitingVerification = false;
    bool desktopUnavailable = false;
    int generation = 0;
    int gestureGeneration = 0;

    // Hit-test snapshot written by UI thread, read by hook thread under SRWLOCK
    SRWLOCK hitLock = SRWLOCK_INIT;
    RECT hitPanelRect{};
    int hitPageStart = 0;
    logic::OverlayLayout hitLayout{};
    uint32_t hitSessionSeq = 0;
    std::atomic<uint32_t> sessionSeq{0};

    int currentHealthIntervalMs = 2000;
};

inline HookState g_hooks;

inline bool AltDown() {
    return (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0 ||
           (GetAsyncKeyState(VK_RMENU) & 0x8000) != 0 ||
           (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
}

inline bool WinDown() {
    return (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 ||
           (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
}

inline bool CtrlDown() {
    return (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0 ||
           (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0 ||
           (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
}

inline bool PostAppMsg(UINT msg, WPARAM wp = 0, LPARAM lp = 0) {
    HWND hwnd = g_hooks.msgHwnd.load(std::memory_order_acquire);
    return hwnd && IsWindow(hwnd) && PostMessageW(hwnd, msg, wp, lp) != FALSE;
}

inline void UpdateHitTestSnapshot(const RECT& panelRect, int pageStart, const logic::OverlayLayout& layout, uint32_t seq) {
    AcquireSRWLockExclusive(&g_hooks.hitLock);
    g_hooks.hitPanelRect = panelRect;
    g_hooks.hitPageStart = pageStart;
    g_hooks.hitLayout = layout;
    g_hooks.hitSessionSeq = seq;
    ReleaseSRWLockExclusive(&g_hooks.hitLock);
}

inline int DesiredHookHealthIntervalMs(bool hasPendingWork, uint32_t idleMs) {
    if (hasPendingWork) return 250;
    if (idleMs < 10000) return 2000;
    if (idleMs < 30000) return 15000;
    return 30000;
}

inline void UpdateHookHealthTimerInterval() {
    HWND hwnd = g_hooks.msgHwnd.load(std::memory_order_acquire);
    if (!hwnd || !IsWindow(hwnd)) return;
    bool pending = !g_hooks.recoveryReason.empty() || g_hooks.awaitingVerification ||
                   g_hooks.probeSentAt >= 0 || g_hooks.desktopUnavailable ||
                   !g_hooks.kbHook.load(std::memory_order_acquire);
    uint32_t idleMs = 0;
    if (!pending) {
        LASTINPUTINFO li{sizeof(li), 0};
        if (GetLastInputInfo(&li)) idleMs = CurrentTick() - li.dwTime;
    }
    int desired = DesiredHookHealthIntervalMs(pending, idleMs);
    if (g_hooks.currentHealthIntervalMs != desired) {
        g_hooks.currentHealthIntervalMs = desired;
        SetTimer(hwnd, kTimerHookHealth, static_cast<UINT>(desired), nullptr);
    }
}

inline void RequestHookRecovery(const std::string& reason) {
    g_hooks.recoveryReason = reason;
    g_hooks.probeSentAt = -1;
    g_hooks.nextProbeAt = 0;
    g_hooks.keysDownSince = 0;
    g_log.HealthLog("recovery requested: " + reason);
    UpdateHookHealthTimerInterval();
}

inline bool HookInputDesktopAvailable() {
    HDESK desktop = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!desktop) return false;
    CloseDesktop(desktop);
    return true;
}

inline bool HookKeysDown() {
    static constexpr int kBlockingKeys[] = {
        VK_TAB, VK_MENU, VK_LMENU, VK_RMENU, VK_SHIFT, VK_LSHIFT, VK_RSHIFT,
        VK_CONTROL, VK_LCONTROL, VK_RCONTROL, VK_LWIN, VK_RWIN, VK_F24
    };
    for (int k : kBlockingKeys) {
        if ((GetAsyncKeyState(k) & 0x8000) != 0) return true;
    }
    return false;
}

inline int SlotAtPhysicalSnapshot(int px, int py, const RECT& panelRect, const logic::OverlayLayout& layout) {
    int lx = px - panelRect.left;
    int ly = py - panelRect.top;
    for (int slot = 0; slot < layout.pageSize; slot++) {
        RECT t = logic::TileRect(layout, slot);
        if (lx >= t.left && lx < t.right && ly >= t.top && ly < t.bottom) return slot;
    }
    return -1;
}

inline LRESULT CALLBACK KbHookProc(int nCode, WPARAM wParam, LPARAM lParam);
inline LRESULT CALLBACK MouseHookProc(int nCode, WPARAM wParam, LPARAM lParam);

inline DWORD WINAPI HookThreadProc(LPVOID) {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    MSG msg{};
    PeekMessageW(&msg, nullptr, WM_USER, WM_USER, PM_NOREMOVE);
    if (g_hooks.readyEvent) SetEvent(g_hooks.readyEvent);

    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        if (msg.hwnd == nullptr) {
            if (msg.message == WM_HOOK_INSTALL_KB) {
                HHOOK replacement = SetWindowsHookExW(WH_KEYBOARD_LL, KbHookProc, GetModuleHandleW(nullptr), 0);
                if (replacement) {
                    HHOOK prev = g_hooks.kbHook.exchange(replacement, std::memory_order_acq_rel);
                    if (prev && prev != replacement) UnhookWindowsHookEx(prev);
                    g_hooks.tabHookDown = false;
                    g_hooks.tabPassedDown = false;
                    g_hooks.altMenuMasked = false;
                    g_hooks.navKeysDownMask.store(0, std::memory_order_release);
                    g_hooks.cmdSuccess.store(true, std::memory_order_release);
                } else {
                    g_hooks.cmdSuccess.store(false, std::memory_order_release);
                }
                if (g_hooks.cmdEvent) SetEvent(g_hooks.cmdEvent);
                continue;
            }
            if (msg.message == WM_HOOK_UNINSTALL_KB) {
                HHOOK prev = g_hooks.kbHook.exchange(nullptr, std::memory_order_acq_rel);
                if (prev) UnhookWindowsHookEx(prev);
                g_hooks.tabHookDown = false;
                g_hooks.tabPassedDown = false;
                g_hooks.altMenuMasked = false;
                g_hooks.navKeysDownMask.store(0, std::memory_order_release);
                g_hooks.cmdSuccess.store(true, std::memory_order_release);
                if (g_hooks.cmdEvent) SetEvent(g_hooks.cmdEvent);
                continue;
            }
            if (msg.message == WM_HOOK_INSTALL_MOUSE) {
                if (!g_hooks.mouseHook.load(std::memory_order_acquire)) {
                    HHOOK mh = SetWindowsHookExW(WH_MOUSE_LL, MouseHookProc, GetModuleHandleW(nullptr), 0);
                    g_hooks.mouseHook.store(mh, std::memory_order_release);
                }
                g_hooks.cmdSuccess.store(g_hooks.mouseHook.load(std::memory_order_acquire) != nullptr, std::memory_order_release);
                if (g_hooks.cmdEvent) SetEvent(g_hooks.cmdEvent);
                continue;
            }
            if (msg.message == WM_HOOK_UNINSTALL_MOUSE) {
                g_hooks.swallowMouseUp.store(false, std::memory_order_release);
                HHOOK prev = g_hooks.mouseHook.exchange(nullptr, std::memory_order_acq_rel);
                if (prev) UnhookWindowsHookEx(prev);
                g_hooks.cmdSuccess.store(true, std::memory_order_release);
                if (g_hooks.cmdEvent) SetEvent(g_hooks.cmdEvent);
                continue;
            }
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    g_hooks.swallowMouseUp.store(false, std::memory_order_release);
    if (HHOOK mh = g_hooks.mouseHook.exchange(nullptr, std::memory_order_acq_rel)) UnhookWindowsHookEx(mh);
    if (HHOOK kh = g_hooks.kbHook.exchange(nullptr, std::memory_order_acq_rel)) UnhookWindowsHookEx(kh);
    return 0;
}

inline bool StartHookThread() {
    if (g_hooks.threadHandle) return true;
    g_hooks.readyEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_hooks.cmdEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!g_hooks.readyEvent || !g_hooks.cmdEvent) return false;
    g_hooks.threadHandle = CreateThread(nullptr, 0, HookThreadProc, nullptr, 0, &g_hooks.threadId);
    if (!g_hooks.threadHandle) {
        CloseHandle(g_hooks.readyEvent); g_hooks.readyEvent = nullptr;
        CloseHandle(g_hooks.cmdEvent); g_hooks.cmdEvent = nullptr;
        return false;
    }
    WaitForSingleObject(g_hooks.readyEvent, 2000);
    return true;
}

inline bool SendHookThreadCmd(UINT msg) {
    if (!g_hooks.threadHandle && !StartHookThread()) return false;
    if (GetCurrentThreadId() == g_hooks.threadId) return false;
    ResetEvent(g_hooks.cmdEvent);
    if (!PostThreadMessageW(g_hooks.threadId, msg, 0, 0)) return false;
    if (WaitForSingleObject(g_hooks.cmdEvent, 2000) != WAIT_OBJECT_0) return false;
    return g_hooks.cmdSuccess.load(std::memory_order_acquire);
}

inline void StopHookThread() {
    if (!g_hooks.threadHandle) return;
    if (g_hooks.threadId != 0) PostThreadMessageW(g_hooks.threadId, WM_QUIT, 0, 0);
    WaitForSingleObject(g_hooks.threadHandle, 2000);
    CloseHandle(g_hooks.threadHandle); g_hooks.threadHandle = nullptr;
    g_hooks.threadId = 0;
    if (g_hooks.readyEvent) { CloseHandle(g_hooks.readyEvent); g_hooks.readyEvent = nullptr; }
    if (g_hooks.cmdEvent) { CloseHandle(g_hooks.cmdEvent); g_hooks.cmdEvent = nullptr; }
}

inline void InstallMouseHook() {
    if (!g_hooks.mouseHook.load(std::memory_order_acquire)) {
        SendHookThreadCmd(WM_HOOK_INSTALL_MOUSE);
    }
}

inline void UninstallMouseHook() {
    if (GetCurrentThreadId() == g_hooks.threadId) {
        g_hooks.swallowMouseUp.store(false, std::memory_order_release);
        if (HHOOK prev = g_hooks.mouseHook.exchange(nullptr, std::memory_order_acq_rel)) {
            UnhookWindowsHookEx(prev);
        }
        return;
    }
    if (g_hooks.mouseHook.load(std::memory_order_acquire)) {
        SendHookThreadCmd(WM_HOOK_UNINSTALL_MOUSE);
    }
}

inline void UninstallKeyboardHook() {
    if (g_hooks.kbHook.load(std::memory_order_acquire)) {
        SendHookThreadCmd(WM_HOOK_UNINSTALL_KB);
    }
}

inline bool IsAltVk(DWORD vkCode) {
    return vkCode == VK_MENU || vkCode == VK_LMENU || vkCode == VK_RMENU;
}

inline bool UpdateAltMenuMaskOnKey(bool& masked, DWORD vkCode, bool up, bool altFlag) {
    bool isAlt = IsAltVk(vkCode);
    if ((isAlt && up) || (!altFlag && !isAlt)) {
        masked = false;
    }
    return isAlt;
}

inline bool SendAltMenuMask() {
    INPUT inputs[2] = {KeyInput(kMenuMaskVk, false), KeyInput(kMenuMaskVk, true)};
    UINT sent = SendInput(2, inputs, sizeof(INPUT));
    if (sent == 1) {
        INPUT rel = KeyInput(kMenuMaskVk, true);
        SendInput(1, &rel, sizeof(INPUT));
    }
    return sent == 2;
}

inline void EnsureAltMenuMasked(bool& masked, bool (*sendMaskFn)() = &SendAltMenuMask) {
    if (!masked && sendMaskFn && sendMaskFn()) {
        masked = true;
    }
}

inline LRESULT CALLBACK KbHookProc(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode >= 0) {
        const auto* s = reinterpret_cast<const KBDLLHOOKSTRUCT*>(lParam);
        if (s->dwExtraInfo == g_hooks.probeTag.load(std::memory_order_acquire)) {
            g_hooks.lastProbeInputTime.store(s->time, std::memory_order_release);
            g_hooks.probeSeen.store(true, std::memory_order_release);
            return 1;
        }
        if (s->dwExtraInfo == kReplayInputTag) {
            return CallNextHookEx(g_hooks.kbHook.load(std::memory_order_relaxed), nCode, wParam, lParam);
        }
        bool up = (s->flags & LLKHF_UP) != 0;
        if (g_committing.load(std::memory_order_acquire) &&
            !g_session.load(std::memory_order_acquire) &&
            !g_act.deferredPending.load(std::memory_order_acquire)) {
            if (up) g_act.handoffLastReleaseTime.store(s->time, std::memory_order_release);
            else g_act.handoffInterveningInput.store(true, std::memory_order_release);
        }
        if (g_act.deferredPending.load(std::memory_order_acquire)) {
            if (up) g_act.deferredLastReleaseTime.store(s->time, std::memory_order_release);
            else CancelDeferredActivation();
        }
        if (s->vkCode == VK_TAB && up) {
            bool consume = g_hooks.tabHookDown && !g_hooks.tabPassedDown;
            g_hooks.tabHookDown = false;
            g_hooks.tabPassedDown = false;
            if (consume) return 1;
        }
        bool altFlag = ((s->flags & LLKHF_ALTDOWN) != 0) || AltDown();
        bool isAltKey = UpdateAltMenuMaskOnKey(g_hooks.altMenuMasked, s->vkCode, up, altFlag);
        bool enabled = g_act.enabled.load(std::memory_order_acquire);
        bool committing = g_committing.load(std::memory_order_acquire);
        bool inSession = g_session.load(std::memory_order_acquire);
        if (enabled && committing && s->vkCode == VK_TAB && !up &&
            logic::ShouldCaptureTab(altFlag, CtrlDown(), WinDown())) {
            g_act.pendingReverse.store((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0, std::memory_order_release);
            g_act.pendingStart.store(true, std::memory_order_release);
            g_hooks.hookEventTime.store(s->time, std::memory_order_release);
            g_hooks.tabHookDown = true;
            g_hooks.tabPassedDown = false;
            EnsureAltMenuMasked(g_hooks.altMenuMasked);
            return 1;
        }
        if (enabled && !committing) {
            if (s->vkCode == VK_TAB && !up && logic::ShouldCaptureTab(altFlag, CtrlDown(), WinDown())) {
                bool rev = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                bool posted = !inSession ? PostAppMsg(WM_APP_START, rev ? 1 : 0)
                                         : PostAppMsg(rev ? WM_APP_PREV : WM_APP_NEXT);
                if (posted) {
                    if (!inSession) g_hooks.hookEventTime.store(s->time, std::memory_order_release);
                    g_hooks.tabHookDown = true;
                    EnsureAltMenuMasked(g_hooks.altMenuMasked);
                    return 1;
                }
            }
            if (inSession && s->vkCode == VK_ESCAPE) {
                if (up) PostAppMsg(WM_APP_CANCEL);
                return 1;
            }
            if (inSession && s->vkCode >= VK_LEFT && s->vkCode <= VK_DOWN) {
                uint32_t bit = 1u << (s->vkCode - VK_LEFT);
                if (up) {
                    if ((g_hooks.navKeysDownMask.load(std::memory_order_acquire) & bit) != 0) {
                        g_hooks.navKeysDownMask.fetch_and(~bit, std::memory_order_acq_rel);
                        return 1;
                    }
                } else {
                    bool postedNav = (s->vkCode == VK_RIGHT) ? PostAppMsg(WM_APP_NEXT)
                                   : (s->vkCode == VK_LEFT) ? PostAppMsg(WM_APP_PREV)
                                   : PostAppMsg(WM_APP_MOVE_ROW, (s->vkCode == VK_UP) ? static_cast<WPARAM>(-1) : 1);
                    if (postedNav) {
                        g_hooks.navKeysDownMask.fetch_or(bit, std::memory_order_acq_rel);
                        return 1;
                    }
                }
            }
            if (inSession && up && isAltKey && !AltDown()) {
                PostAppMsg(WM_APP_COMMIT);
            }
        }
        if (s->vkCode == VK_TAB && !up) g_hooks.tabPassedDown = true;
    }
    return CallNextHookEx(g_hooks.kbHook.load(std::memory_order_relaxed), nCode, wParam, lParam);
}

inline LRESULT CALLBACK MouseHookProc(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode >= 0 && g_committing.load(std::memory_order_acquire) &&
        !g_session.load(std::memory_order_acquire) &&
        !g_act.deferredPending.load(std::memory_order_acquire)) {
        const auto* mouse = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
        if (wParam == WM_LBUTTONUP || wParam == WM_RBUTTONUP || wParam == WM_MBUTTONUP || wParam == WM_XBUTTONUP) {
            g_act.handoffLastReleaseTime.store(mouse->time, std::memory_order_release);
        } else {
            g_act.handoffInterveningInput.store(true, std::memory_order_release);
        }
    }
    if (nCode >= 0 && g_act.deferredPending.load(std::memory_order_acquire) &&
        !g_session.load(std::memory_order_acquire)) {
        const auto* mouse = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
        if (wParam == WM_LBUTTONUP || wParam == WM_RBUTTONUP || wParam == WM_MBUTTONUP || wParam == WM_XBUTTONUP) {
            g_act.deferredLastReleaseTime.store(mouse->time, std::memory_order_release);
        } else {
            CancelDeferredActivation();
        }
    }
    if (nCode >= 0 && g_hooks.swallowMouseUp.load(std::memory_order_acquire)) {
        if (wParam == WM_LBUTTONUP) {
            g_hooks.swallowMouseUp.store(false, std::memory_order_release);
            if (!g_session.load(std::memory_order_acquire) && !g_act.deferredPending.load(std::memory_order_acquire)) {
                UninstallMouseHook();
            }
            return 1;
        }
        if (static_cast<int32_t>(CurrentTick() - g_hooks.swallowMouseUpAt) > 5000) {
            g_hooks.swallowMouseUp.store(false, std::memory_order_release);
            if (!g_session.load(std::memory_order_acquire) && !g_act.deferredPending.load(std::memory_order_acquire)) {
                UninstallMouseHook();
            }
        }
    }
    if (nCode >= 0 && g_session.load(std::memory_order_acquire) && g_act.enabled.load(std::memory_order_acquire)) {
        const auto* s = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
        if (wParam == WM_LBUTTONDOWN) {
            RECT panelRect{};
            int pageStart = 0;
            logic::OverlayLayout layout{};
            uint32_t seq = 0;
            AcquireSRWLockShared(&g_hooks.hitLock);
            panelRect = g_hooks.hitPanelRect;
            pageStart = g_hooks.hitPageStart;
            layout = g_hooks.hitLayout;
            seq = g_hooks.hitSessionSeq;
            ReleaseSRWLockShared(&g_hooks.hitLock);

            bool inside = s->pt.x >= panelRect.left && s->pt.x < panelRect.right &&
                          s->pt.y >= panelRect.top && s->pt.y < panelRect.bottom;
            if (inside) {
                int slot = SlotAtPhysicalSnapshot(s->pt.x, s->pt.y, panelRect, layout);
                if (slot >= 0) {
                    g_hooks.swallowMouseUp.store(true, std::memory_order_release);
                    g_hooks.swallowMouseUpAt = CurrentTick();
                    size_t idx = static_cast<size_t>(pageStart + slot);
                    PostAppMsg(WM_APP_COMMITAT, static_cast<WPARAM>(idx), static_cast<LPARAM>(seq));
                    return 1;
                }
                return 0;
            }
            g_hooks.swallowMouseUp.store(true, std::memory_order_release);
            g_hooks.swallowMouseUpAt = CurrentTick();
            PostAppMsg(WM_APP_CANCEL);
            return 1;
        }
        if (wParam == WM_LBUTTONUP && g_hooks.swallowMouseUp.load(std::memory_order_acquire)) {
            g_hooks.swallowMouseUp.store(false, std::memory_order_release);
            return 1;
        }
        if (wParam == WM_MOUSEWHEEL) {
            short delta = static_cast<short>(HIWORD(s->mouseData));
            PostAppMsg(delta > 0 ? WM_APP_PREV : WM_APP_NEXT);
            return 1;
        }
    }
    return CallNextHookEx(g_hooks.mouseHook.load(std::memory_order_relaxed), nCode, wParam, lParam);
}

inline bool InstallKeyboardHook(const std::string& reason) {
    if (!SendHookThreadCmd(WM_HOOK_INSTALL_KB)) {
        g_log.HealthLog("hook install failed reason=" + reason + " error=" + std::to_string(GetLastError()));
        return false;
    }
    g_hooks.generation++;
    g_hooks.awaitingVerification = true;
    g_act.pendingStart.store(false, std::memory_order_release);
    g_act.pendingReverse.store(false, std::memory_order_release);
    g_hooks.keysDownSince = 0;
    g_log.HealthLog("hook installed generation=" + std::to_string(g_hooks.generation) + " reason=" + reason +
                    " tid=" + std::to_string(g_hooks.threadId) + "; awaiting input callback");
    return true;
}

inline bool SendHookProbe(int64_t nowMs) {
    LASTINPUTINFO li{sizeof(li), 0};
    if (GetLastInputInfo(&li)) g_hooks.lastCheckedInputTime = li.dwTime;
    INPUT in = KeyInput(VK_F24, true, g_hooks.probeTag.load(std::memory_order_acquire));
    uint32_t tick = CurrentTick();
    g_hooks.lastProbeInputTime.store(tick, std::memory_order_release);
    in.ki.time = tick;
    g_hooks.probeSeen.store(false, std::memory_order_release);
    g_hooks.probeSentAt = nowMs;
    if (SendInput(1, &in, sizeof(INPUT)) == 1) return true;
    g_hooks.probeSentAt = -1;
    return false;
}

inline bool HookInputNeedsProbe(uint32_t lastInputTime) {
    return lastInputTime != g_hooks.lastCheckedInputTime &&
           lastInputTime != g_hooks.lastProbeInputTime.load(std::memory_order_acquire);
}

struct HookKeysGate {
    bool defer = false;
    bool logRecoveryProceeding = false;
};

inline HookKeysGate EvaluateHookKeysGate(bool needsRecovery, bool keysDown,
                                         int64_t& keysDownSince, int64_t nowMs) {
    if (!keysDown) {
        keysDownSince = 0;
        return {};
    }
    if (keysDownSince == 0) keysDownSince = nowMs;
    if (nowMs - keysDownSince < kHookRecoveryKeysBlockMs) {
        return HookKeysGate{true, false};
    }
    keysDownSince = nowMs;
    return HookKeysGate{false, needsRecovery};
}

inline void HookHealthTick(int64_t nowMs) {
    if (g_exitRequested || !g_act.enabled || g_session || g_committing) return;
    if (!HookInputDesktopAvailable()) {
        if (!g_hooks.desktopUnavailable) g_log.HealthLog("input desktop unavailable; health checks paused");
        g_hooks.desktopUnavailable = true;
        g_hooks.probeSentAt = -1;
        return;
    }
    if (g_hooks.desktopUnavailable) {
        g_hooks.desktopUnavailable = false;
        RequestHookRecovery("input desktop available again");
    }
    if (g_hooks.probeSentAt >= 0) {
        if (g_hooks.probeSeen) {
            if (g_hooks.awaitingVerification)
                g_log.HealthLog("hook input verified generation=" + std::to_string(g_hooks.generation));
            g_hooks.awaitingVerification = false;
            g_hooks.probeSentAt = -1;
            g_hooks.nextProbeAt = nowMs + kHookProbeIntervalMs;
        } else if (nowMs - g_hooks.probeSentAt >= kHookProbeTimeoutMs) {
            g_log.HealthLog("hook input probe timed out generation=" + std::to_string(g_hooks.generation));
            g_hooks.recoveryReason = "input callback missing";
            g_hooks.probeSentAt = -1;
            g_hooks.nextProbeAt = nowMs;
        } else {
            return;
        }
    }
    if (nowMs < g_hooks.nextProbeAt) {
        g_hooks.keysDownSince = 0;
        return;
    }
    if (g_hooks.kbHook.load(std::memory_order_acquire) && g_hooks.recoveryReason.empty() && !g_hooks.awaitingVerification) {
        LASTINPUTINFO li{sizeof(li), 0};
        if (!GetLastInputInfo(&li) || !HookInputNeedsProbe(li.dwTime)) {
            g_hooks.keysDownSince = 0;
            return;
        }
    }
    bool needsRecovery = (!g_hooks.kbHook.load(std::memory_order_acquire) || !g_hooks.recoveryReason.empty());
    HookKeysGate gate = EvaluateHookKeysGate(needsRecovery, HookKeysDown(), g_hooks.keysDownSince, nowMs);
    if (gate.defer) return;
    if (gate.logRecoveryProceeding) {
        g_log.HealthLog("hook recovery proceeding despite keys held down");
    }
    if (needsRecovery) {
        std::string r = g_hooks.recoveryReason.empty() ? "missing hook" : g_hooks.recoveryReason;
        if (!InstallKeyboardHook(r)) {
            g_hooks.nextProbeAt = nowMs + 5000;
            return;
        }
        g_hooks.recoveryReason.clear();
    }
    g_hooks.nextProbeAt = nowMs + kHookProbeIntervalMs;
    if (!SendHookProbe(nowMs)) {
        g_log.HealthLog("hook input probe blocked error=" + std::to_string(GetLastError()) + "; will retry");
    }
}

inline void ReplayNativeTab(bool reverse) {
    bool addAlt = !AltDown();
    bool addShift = reverse && (GetAsyncKeyState(VK_SHIFT) & 0x8000) == 0;
    INPUT inputs[6]{};
    UINT count = 0;
    if (addAlt) inputs[count++] = KeyInput(VK_MENU, false);
    if (addShift) inputs[count++] = KeyInput(VK_SHIFT, false);
    inputs[count++] = KeyInput(VK_TAB, false);
    inputs[count++] = KeyInput(VK_TAB, true);
    if (addShift) inputs[count++] = KeyInput(VK_SHIFT, true);
    if (addAlt) inputs[count++] = KeyInput(VK_MENU, true);
    UINT sent = SendInput(count, inputs, sizeof(INPUT));
    g_log.Log(std::string("alt+tab fallback: native replay ") + (sent == count ? "ok" : "FAILED") +
              " reverse=" + (reverse ? "True" : "False"));
    if (sent > 0 && sent < count) {
        bool alt = false, shift = false, tab = false;
        for (UINT i = 0; i < sent; i++) {
            bool down = (inputs[i].ki.dwFlags & KEYEVENTF_KEYUP) == 0;
            if (inputs[i].ki.wVk == VK_MENU) alt = down;
            if (inputs[i].ki.wVk == VK_SHIFT) shift = down;
            if (inputs[i].ki.wVk == VK_TAB) tab = down;
        }
        INPUT rel[3]{};
        UINT rc = 0;
        if (tab) rel[rc++] = KeyInput(VK_TAB, true);
        if (shift) rel[rc++] = KeyInput(VK_SHIFT, true);
        if (alt) rel[rc++] = KeyInput(VK_MENU, true);
        if (rc > 0) SendInput(rc, rel, sizeof(INPUT));
    }
}

} // namespace apphopper
