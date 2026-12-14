#pragma once

#include "activation.hpp"
#include "logic.hpp"

namespace apphopper {

inline constexpr int kHookProbeTimeoutMs = 1500;
inline constexpr int kHookProbeIntervalMs = 2000;
inline constexpr int64_t kHookRecoveryKeysBlockMs = 2000;

struct HookState {
    HHOOK kbHook = nullptr;
    HHOOK mouseHook = nullptr;
    HWND msgHwnd = nullptr;

    bool tabHookDown = false;
    bool tabPassedDown = false;
    uint32_t navKeysDownMask = 0;
    uint32_t hookEventTime = 0;

    ULONG_PTR probeTag = 0;
    bool probeSeen = false;
    int64_t probeSentAt = -1;
    int64_t nextProbeAt = 0;
    int64_t keysDownSince = 0;
    uint32_t lastCheckedInputTime = 0;
    uint32_t lastProbeInputTime = 0;
    std::string recoveryReason;
    bool awaitingVerification = false;
    bool desktopUnavailable = false;
    int generation = 0;
    int gestureGeneration = 0;

    bool swallowMouseUp = false;
    uint32_t swallowMouseUpAt = 0;
    RECT panelRect{};
    int pageStart = 0;
    logic::OverlayLayout layout{};
    const std::vector<AppEntry>* apps = nullptr;
    std::string pendingCommitKey;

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

inline bool PostAppMsg(UINT msg, WPARAM wp = 0) {
    return g_hooks.msgHwnd && IsWindow(g_hooks.msgHwnd) && PostMessageW(g_hooks.msgHwnd, msg, wp, 0) != FALSE;
}

inline int DesiredHookHealthIntervalMs(bool hasPendingWork, uint32_t idleMs) {
    if (hasPendingWork) return 250;
    if (idleMs < 10000) return 2000;
    if (idleMs < 30000) return 15000;
    return 30000;
}

inline void UpdateHookHealthTimerInterval() {
    if (!g_hooks.msgHwnd || !IsWindow(g_hooks.msgHwnd)) return;
    bool pending = !g_hooks.recoveryReason.empty() || g_hooks.awaitingVerification ||
                   g_hooks.probeSentAt >= 0 || g_hooks.desktopUnavailable || !g_hooks.kbHook;
    uint32_t idleMs = 0;
    if (!pending) {
        LASTINPUTINFO li{sizeof(li), 0};
        if (GetLastInputInfo(&li)) idleMs = CurrentTick() - li.dwTime;
    }
    int desired = DesiredHookHealthIntervalMs(pending, idleMs);
    if (g_hooks.currentHealthIntervalMs != desired) {
        g_hooks.currentHealthIntervalMs = desired;
        SetTimer(g_hooks.msgHwnd, kTimerHookHealth, static_cast<UINT>(desired), nullptr);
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

inline int SlotAtPhysical(int px, int py) {
    int lx = px - g_hooks.panelRect.left;
    int ly = py - g_hooks.panelRect.top;
    for (int slot = 0; slot < g_hooks.layout.pageSize; slot++) {
        RECT t = logic::TileRect(g_hooks.layout, slot);
        if (lx >= t.left && lx < t.right && ly >= t.top && ly < t.bottom) return slot;
    }
    return -1;
}

inline LRESULT CALLBACK MouseHookProc(int nCode, WPARAM wParam, LPARAM lParam);

inline void InstallMouseHook() {
    g_hooks.panelRect = RECT{g_hooks.layout.panelX, g_hooks.layout.panelY,
                             g_hooks.layout.panelX + g_hooks.layout.panelW,
                             g_hooks.layout.panelY + g_hooks.layout.panelH};
    if (!g_hooks.mouseHook) {
        g_hooks.mouseHook = SetWindowsHookExW(WH_MOUSE_LL, MouseHookProc, GetModuleHandleW(nullptr), 0);
    }
}

inline void UninstallMouseHook() {
    g_hooks.swallowMouseUp = false;
    if (g_hooks.mouseHook) {
        UnhookWindowsHookEx(g_hooks.mouseHook);
        g_hooks.mouseHook = nullptr;
    }
}

inline LRESULT CALLBACK KbHookProc(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode >= 0) {
        const auto* s = reinterpret_cast<const KBDLLHOOKSTRUCT*>(lParam);
        if (s->dwExtraInfo == g_hooks.probeTag) {
            g_hooks.probeSeen = true;
            g_hooks.lastProbeInputTime = s->time;
            return 1;
        }
        if (s->dwExtraInfo == kReplayInputTag) {
            return CallNextHookEx(g_hooks.kbHook, nCode, wParam, lParam);
        }
        bool up = (s->flags & LLKHF_UP) != 0;
        if (g_committing && !g_session && !g_act.deferredPending) {
            if (up) g_act.handoffLastReleaseTime = s->time;
            else g_act.handoffInterveningInput = true;
        }
        if (g_act.deferredPending) {
            if (up) g_act.deferredLastReleaseTime = s->time;
            else CancelDeferredActivation();
        }
        if (s->vkCode == VK_TAB && up) {
            bool consume = g_hooks.tabHookDown && !g_hooks.tabPassedDown;
            g_hooks.tabHookDown = false;
            g_hooks.tabPassedDown = false;
            if (consume) return 1;
        }
        bool altFlag = ((s->flags & LLKHF_ALTDOWN) != 0) || AltDown();
        if (g_act.enabled && g_committing && s->vkCode == VK_TAB && !up &&
            logic::ShouldCaptureTab(altFlag, CtrlDown(), WinDown())) {
            g_act.pendingStart = true;
            g_act.pendingReverse = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
            g_hooks.hookEventTime = s->time;
            g_hooks.tabHookDown = true;
            g_hooks.tabPassedDown = false;
            return 1;
        }
        if (g_act.enabled && !g_committing) {
            if (s->vkCode == VK_TAB && !up && logic::ShouldCaptureTab(altFlag, CtrlDown(), WinDown())) {
                bool rev = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                bool posted = !g_session ? PostAppMsg(WM_APP_START, rev ? 1 : 0)
                                         : PostAppMsg(rev ? WM_APP_PREV : WM_APP_NEXT);
                if (posted) {
                    if (!g_session) g_hooks.hookEventTime = s->time;
                    g_hooks.tabHookDown = true;
                    return 1;
                }
            }
            if (g_session && s->vkCode == VK_ESCAPE) {
                if (up) PostAppMsg(WM_APP_CANCEL);
                return 1;
            }
            if (g_session && s->vkCode >= VK_LEFT && s->vkCode <= VK_DOWN) {
                uint32_t bit = 1u << (s->vkCode - VK_LEFT);
                if (up) {
                    if ((g_hooks.navKeysDownMask & bit) != 0) {
                        g_hooks.navKeysDownMask &= ~bit;
                        return 1;
                    }
                } else {
                    bool postedNav = (s->vkCode == VK_RIGHT) ? PostAppMsg(WM_APP_NEXT)
                                   : (s->vkCode == VK_LEFT) ? PostAppMsg(WM_APP_PREV)
                                   : PostAppMsg(WM_APP_MOVE_ROW, (s->vkCode == VK_UP) ? static_cast<WPARAM>(-1) : 1);
                    if (postedNav) {
                        g_hooks.navKeysDownMask |= bit;
                        return 1;
                    }
                }
            }
            if (g_session && up &&
                (s->vkCode == VK_MENU || s->vkCode == VK_LMENU || s->vkCode == VK_RMENU) &&
                !AltDown()) {
                PostAppMsg(WM_APP_COMMIT);
            }
        }
        if (s->vkCode == VK_TAB && !up) g_hooks.tabPassedDown = true;
    }
    return CallNextHookEx(g_hooks.kbHook, nCode, wParam, lParam);
}

inline LRESULT CALLBACK MouseHookProc(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode >= 0 && g_committing && !g_session && !g_act.deferredPending) {
        const auto* mouse = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
        if (wParam == WM_LBUTTONUP || wParam == WM_RBUTTONUP || wParam == WM_MBUTTONUP || wParam == WM_XBUTTONUP) {
            g_act.handoffLastReleaseTime = mouse->time;
        } else {
            g_act.handoffInterveningInput = true;
        }
    }
    if (nCode >= 0 && g_act.deferredPending && !g_session) {
        const auto* mouse = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
        if (wParam == WM_LBUTTONUP || wParam == WM_RBUTTONUP || wParam == WM_MBUTTONUP || wParam == WM_XBUTTONUP) {
            g_act.deferredLastReleaseTime = mouse->time;
        } else {
            CancelDeferredActivation();
        }
    }
    if (nCode >= 0 && g_hooks.swallowMouseUp) {
        if (wParam == WM_LBUTTONUP) {
            g_hooks.swallowMouseUp = false;
            if (!g_session && !g_act.deferredPending) UninstallMouseHook();
            return 1;
        }
        if (static_cast<int32_t>(CurrentTick() - g_hooks.swallowMouseUpAt) > 5000) {
            g_hooks.swallowMouseUp = false;
            if (!g_session && !g_act.deferredPending) UninstallMouseHook();
        }
    }
    if (nCode >= 0 && g_session && g_act.enabled) {
        const auto* s = reinterpret_cast<const MSLLHOOKSTRUCT*>(lParam);
        if (wParam == WM_LBUTTONDOWN) {
            bool inside = s->pt.x >= g_hooks.panelRect.left && s->pt.x < g_hooks.panelRect.right &&
                          s->pt.y >= g_hooks.panelRect.top && s->pt.y < g_hooks.panelRect.bottom;
            if (inside) {
                int slot = SlotAtPhysical(s->pt.x, s->pt.y);
                if (slot >= 0) {
                    g_hooks.swallowMouseUp = true;
                    g_hooks.swallowMouseUpAt = CurrentTick();
                    size_t idx = static_cast<size_t>(g_hooks.pageStart + slot);
                    g_hooks.pendingCommitKey = (g_hooks.apps && idx < g_hooks.apps->size()) ? (*g_hooks.apps)[idx].key : std::string{};
                    PostAppMsg(WM_APP_COMMITAT, static_cast<WPARAM>(idx));
                    return 1;
                }
                return 0;
            }
            g_hooks.swallowMouseUp = true;
            g_hooks.swallowMouseUpAt = CurrentTick();
            PostAppMsg(WM_APP_CANCEL);
            return 1;
        }
        if (wParam == WM_LBUTTONUP && g_hooks.swallowMouseUp) {
            g_hooks.swallowMouseUp = false;
            return 1;
        }
        if (wParam == WM_MOUSEWHEEL) {
            short delta = static_cast<short>(HIWORD(s->mouseData));
            PostAppMsg(delta > 0 ? WM_APP_PREV : WM_APP_NEXT);
            return 1;
        }
    }
    return CallNextHookEx(g_hooks.mouseHook, nCode, wParam, lParam);
}

inline bool InstallKeyboardHook(const std::string& reason) {
    HHOOK replacement = SetWindowsHookExW(WH_KEYBOARD_LL, KbHookProc, GetModuleHandleW(nullptr), 0);
    if (!replacement) {
        g_log.HealthLog("hook install failed reason=" + reason + " error=" + std::to_string(GetLastError()));
        return false;
    }
    HHOOK previous = g_hooks.kbHook;
    g_hooks.kbHook = replacement;
    if (previous && previous != replacement) UnhookWindowsHookEx(previous);
    g_hooks.generation++;
    g_hooks.awaitingVerification = true;
    g_hooks.tabHookDown = g_hooks.tabPassedDown = g_act.pendingStart = g_act.pendingReverse = false;
    g_hooks.navKeysDownMask = 0;
    g_hooks.keysDownSince = 0;
    g_log.HealthLog("hook installed generation=" + std::to_string(g_hooks.generation) + " reason=" + reason + "; awaiting input callback");
    return true;
}

inline bool SendHookProbe(int64_t nowMs) {
    LASTINPUTINFO li{sizeof(li), 0};
    if (GetLastInputInfo(&li)) g_hooks.lastCheckedInputTime = li.dwTime;
    INPUT in = KeyInput(VK_F24, true, g_hooks.probeTag);
    g_hooks.lastProbeInputTime = CurrentTick();
    in.ki.time = g_hooks.lastProbeInputTime;
    g_hooks.probeSeen = false;
    g_hooks.probeSentAt = nowMs;
    if (SendInput(1, &in, sizeof(INPUT)) == 1) return true;
    g_hooks.probeSentAt = -1;
    return false;
}

inline bool HookInputNeedsProbe(uint32_t lastInputTime) {
    return lastInputTime != g_hooks.lastCheckedInputTime && lastInputTime != g_hooks.lastProbeInputTime;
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
    if (g_hooks.kbHook && g_hooks.recoveryReason.empty() && !g_hooks.awaitingVerification) {
        LASTINPUTINFO li{sizeof(li), 0};
        if (!GetLastInputInfo(&li) || !HookInputNeedsProbe(li.dwTime)) {
            g_hooks.keysDownSince = 0;
            return;
        }
    }
    bool needsRecovery = (!g_hooks.kbHook || !g_hooks.recoveryReason.empty());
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
