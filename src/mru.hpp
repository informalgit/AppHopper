#pragma once

#include "window_table.hpp"

namespace apphopper {

struct ForegroundWindow {
    HWND hwnd = nullptr;
    DWORD thread = 0;
    DWORD pid = 0;
    std::wstring appId;
    uint32_t tick = 0;
    uint32_t enteredTick = 0;
    bool fromPoll = false;
};

inline constexpr size_t kMruLimit = 24;
inline constexpr uint32_t kShortRoundTripMs = 400;
inline constexpr uint32_t kGhostFocusRoundTripMs = 250;
inline constexpr uint32_t kRecentlyForegroundMs = 15000;
inline constexpr uint32_t kForegroundWatermarkWindowMs = 1000;
inline constexpr int kForegroundRecheckMaxRetries = 4;
inline constexpr UINT kForegroundRecheckInitialMs = 100;
inline constexpr UINT kForegroundRecheckRetryMs = 150;
inline constexpr int32_t kPendingForegroundMaxAgeMs = 2000;

struct PendingForeground {
    HWND hwnd = nullptr;
    uint32_t eventTick = 0;
    int retriesRemaining = 0;
};

inline std::vector<ForegroundWindow> g_mru;
inline ForegroundWindow g_observedForeground;
inline PendingForeground g_pendingForeground;
inline void (*g_foregroundRecheckTimerControl)(bool arm, UINT delayMs) = nullptr;
inline uint32_t g_ignoreForegroundThrough = 0;
inline bool g_hasForegroundWatermark = false;
inline HWINEVENTHOOK g_foregroundHook = nullptr;
inline HWND g_lastReconciledRawForeground = nullptr;
inline HWND g_lastReconciledRepForeground = nullptr;

// Shared session flags declared here and owned by app state
inline std::atomic<bool> g_session{false};
inline std::atomic<bool> g_committing{false};
inline std::atomic<bool> g_exitRequested{false};

inline bool IsOwnWindow(HWND hwnd) {
    if (!hwnd) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    return pid != 0 && pid == GetCurrentProcessId();
}

inline bool IsHiddenOrToolForeground(HWND hwnd) {
    if (!hwnd) return true;
    LONG rawEx = GetWindowLongW(hwnd, GWL_EXSTYLE);
    bool rawToolOnly = (rawEx & WS_EX_TOOLWINDOW) != 0 && (rawEx & WS_EX_APPWINDOW) == 0;
    return !IsWindowVisible(hwnd) || rawToolOnly;
}

class EligibleForeground;
inline EligibleForeground ResolveEligibleForeground(HWND raw, bool ignoreOwn, const char** rejectReason = nullptr);

class EligibleForeground {
    HWND rep_ = nullptr;
    explicit EligibleForeground(HWND rep) : rep_(rep) {}
    friend EligibleForeground ResolveEligibleForeground(HWND raw, bool ignoreOwn, const char** rejectReason);
public:
    EligibleForeground() = default;
    HWND hwnd() const { return rep_; }
    explicit operator bool() const { return rep_ != nullptr; }
};

inline EligibleForeground ResolveEligibleForeground(HWND raw, bool ignoreOwn, const char** rejectReason) {
    auto fail = [&](const char* r) {
        if (rejectReason) *rejectReason = r;
        return EligibleForeground{};
    };
    if (!raw) return fail("null");
    if (ignoreOwn && IsOwnWindow(raw)) return fail("own");
    if (IsHiddenOrToolForeground(raw)) return fail("hidden-or-tool");
    HWND rep = NormalizeForeground(raw);
    if (!rep) return fail("unnormalized");
    if (AltTabIneligibilityReason(rep) != nullptr) return fail("ineligible");
    if (rejectReason) *rejectReason = nullptr;
    return EligibleForeground(rep);
}

namespace mru_detail {

inline ForegroundWindow MakeForegroundWindow(HWND hwnd, uint32_t tick) {
    ForegroundWindow fw;
    if (!hwnd) return fw;
    DWORD pid = 0;
    DWORD thread = GetWindowThreadProcessId(hwnd, &pid);
    if (thread == 0) return fw;
    std::wstring appId = UwpAppId(hwnd);
    if (appId.empty() && ClassNameOf(hwnd) == kClassCoreWindow) appId = AppIdOfProcess(pid);
    fw.hwnd = hwnd;
    fw.thread = thread;
    fw.pid = pid;
    fw.appId = std::move(appId);
    fw.tick = tick;
    fw.enteredTick = tick;
    return fw;
}

inline ForegroundWindow CaptureForeground(EligibleForeground eligible, uint32_t tick) {
    return eligible ? MakeForegroundWindow(eligible.hwnd(), tick) : ForegroundWindow{};
}

inline ForegroundWindow CaptureExplicitActivation(HWND hwnd, uint32_t tick) {
    return MakeForegroundWindow(hwnd, tick);
}

} // namespace mru_detail

inline bool SameForegroundWindow(const ForegroundWindow& a, const ForegroundWindow& b) {
    return a.hwnd != nullptr && a.hwnd == b.hwnd && a.thread == b.thread && a.pid == b.pid;
}

inline bool IsOriginalWindow(const ForegroundWindow& entry) {
    if (!entry.hwnd || !IsWindow(entry.hwnd)) return false;
    DWORD pid = 0;
    DWORD thread = GetWindowThreadProcessId(entry.hwnd, &pid);
    return thread == entry.thread && pid == entry.pid;
}

namespace mru_detail {

inline void PushMru(const ForegroundWindow& entry, uint32_t now) {
    if (!entry.hwnd) return;
    auto dup = std::find_if(g_mru.begin(), g_mru.end(), [&](const ForegroundWindow& x) {
        return SameForegroundWindow(x, entry);
    });
    if (dup != g_mru.end()) {
        g_mru.erase(dup);
    } else if (!entry.appId.empty()) {
        for (auto it = g_mru.begin(); it != g_mru.end();) {
            if (!IsOriginalWindow(*it) && EqualsOrdinalIgnoreCase(it->appId, entry.appId)) {
                it = g_mru.erase(it);
            } else {
                ++it;
            }
        }
    }
    ForegroundWindow copy = entry;
    copy.tick = now;
    copy.fromPoll = false;
    g_mru.insert(g_mru.begin(), std::move(copy));
    if (g_mru.size() > kMruLimit) g_mru.resize(kMruLimit);
}

inline void ObserveForeground(const ForegroundWindow& current) {
    if (!current.hwnd) return;
    if (SameForegroundWindow(current, g_observedForeground)) {
        g_observedForeground.tick = current.tick;
        if (!current.fromPoll) g_observedForeground.fromPoll = false;
        return;
    }
    if (g_observedForeground.hwnd) {
        uint32_t baseTick = g_observedForeground.enteredTick ? g_observedForeground.enteredTick : g_observedForeground.tick;
        int32_t dwellMs = static_cast<int32_t>(current.tick - baseTick);
        bool returningToPrevious = !g_mru.empty() && SameForegroundWindow(current, g_mru[0]);
        bool ghostRoundTrip = returningToPrevious &&
            (dwellMs < static_cast<int32_t>(kGhostFocusRoundTripMs) ||
             (dwellMs < static_cast<int32_t>(kShortRoundTripMs) &&
              AltTabIneligibilityReason(g_observedForeground.hwnd) != nullptr));
        if (ghostRoundTrip) {
            g_log.HealthLog("mru ignored ghost roundtrip hwnd=" + FormatHexPtr(g_observedForeground.hwnd) +
                            " dwellMs=" + std::to_string(dwellMs));
        } else {
            PushMru(g_observedForeground, current.tick);
        }
    }
    g_observedForeground = current;
}

} // namespace mru_detail

inline bool MatchesForegroundCandidate(HWND candidate, HWND liveFg) {
    if (!candidate || !liveFg) return false;
    if (candidate == liveFg) return true;
    if (OwnerChainRoot(liveFg) == candidate) return true;
    return GetAncestor(liveFg, GA_ROOT) == candidate;
}

inline void ClearPendingForeground() {
    g_pendingForeground = PendingForeground{};
    if (g_foregroundRecheckTimerControl) g_foregroundRecheckTimerControl(false, 0);
}

inline void ArmPendingForeground(HWND raw, uint32_t eventTick, bool ignoreOwn = true) {
    if (!raw || (ignoreOwn && IsOwnWindow(raw))) return;
    if (g_pendingForeground.hwnd != raw) {
        g_pendingForeground = PendingForeground{raw, eventTick, kForegroundRecheckMaxRetries};
        if (g_foregroundRecheckTimerControl) g_foregroundRecheckTimerControl(true, kForegroundRecheckInitialMs);
    } else if (g_pendingForeground.retriesRemaining <= 0) {
        g_pendingForeground.retriesRemaining = 1;
        if (g_foregroundRecheckTimerControl) g_foregroundRecheckTimerControl(true, kForegroundRecheckInitialMs);
    }
}

namespace mru_detail {

inline bool ObserveLiveForegroundCandidate(HWND liveFg, uint32_t now, bool ignoreOwn = true) {
    EligibleForeground eligible = ResolveEligibleForeground(liveFg, ignoreOwn);
    if (!eligible) return false;
    ForegroundWindow current = CaptureForeground(eligible, now);
    if (!current.hwnd) return false;
    if (g_pendingForeground.hwnd && MatchesForegroundCandidate(g_pendingForeground.hwnd, liveFg)) {
        int32_t ageMs = static_cast<int32_t>(now - g_pendingForeground.eventTick);
        if (ageMs >= 0 && ageMs < kPendingForegroundMaxAgeMs) {
            current.enteredTick = g_pendingForeground.eventTick;
        }
    }
    g_lastReconciledRawForeground = liveFg;
    g_lastReconciledRepForeground = eligible.hwnd();
    ObserveForeground(current);
    ClearPendingForeground();
    return true;
}

} // namespace mru_detail

inline bool SyncForegroundMru(HWND rawForeground, bool ignoreOwn = false) {
    uint32_t tick = CurrentTick();
    EligibleForeground eligible = ResolveEligibleForeground(rawForeground, ignoreOwn);
    if (!eligible) {
        if (g_observedForeground.hwnd && AltTabIneligibilityReason(g_observedForeground.hwnd) == nullptr) {
            mru_detail::PushMru(g_observedForeground, tick);
        }
        return true;
    }
    ClearPendingForeground();
    ForegroundWindow current = mru_detail::CaptureForeground(eligible, tick);
    bool wasObserved = current.hwnd != nullptr && SameForegroundWindow(current, g_observedForeground) && !g_observedForeground.fromPoll;
    if (current.hwnd) {
        current.fromPoll = !wasObserved;
        mru_detail::ObserveForeground(current);
        mru_detail::PushMru(g_observedForeground, tick);
    }
    return wasObserved;
}

inline void RememberActivation(HWND source, HWND target) {
    ClearPendingForeground();
    uint32_t tick = CurrentTick();
    HWND targetNorm = NormalizeForeground(target);
    if (!targetNorm) targetNorm = RepresentativeOf(target);
    ForegroundWindow entered = mru_detail::CaptureExplicitActivation(targetNorm, tick);
    if (!entered.hwnd) return;

    HWND sourceNorm = NormalizeForeground(source);
    if (!sourceNorm) sourceNorm = RepresentativeOf(source);
    ForegroundWindow left = mru_detail::CaptureExplicitActivation(sourceNorm, tick);
    if (!left.hwnd && !g_mru.empty() && g_mru[0].hwnd == source) left = g_mru[0];
    if (left.hwnd && AltTabIneligibilityReason(left.hwnd) == nullptr) mru_detail::PushMru(left, tick);
    mru_detail::PushMru(entered, tick);
    g_observedForeground = std::move(entered);
    g_lastReconciledRawForeground = nullptr;
    g_lastReconciledRepForeground = nullptr;
}

inline void HandleForegroundEvent(HWND hwnd, uint32_t eventTime, uint32_t now,
                                  bool ignoreOwn, bool verifyLiveForeground = false) {
    if (!hwnd || g_committing) return;
    if (g_hasForegroundWatermark) {
        if (static_cast<uint32_t>(now - g_ignoreForegroundThrough) >= kForegroundWatermarkWindowMs) {
            g_hasForegroundWatermark = false;
        } else if (static_cast<int32_t>(eventTime - g_ignoreForegroundThrough) <= 0) {
            return;
        } else {
            g_hasForegroundWatermark = false;
        }
    }
    const char* rejectReason = nullptr;
    EligibleForeground eligible = ResolveEligibleForeground(hwnd, ignoreOwn, &rejectReason);
    if (!eligible) {
        if (verifyLiveForeground && rejectReason && std::strcmp(rejectReason, "hidden-or-tool") == 0) {
            g_log.HealthLog("mru ignored hidden/tool foreground raw=" + FormatHexPtr(hwnd));
        }
        if (rejectReason && std::strcmp(rejectReason, "null") != 0 && std::strcmp(rejectReason, "own") != 0) {
            ArmPendingForeground(hwnd, eventTime, ignoreOwn);
        }
        return;
    }
    HWND rep = eligible.hwnd();
    if (verifyLiveForeground) {
        HWND liveFg = GetForegroundWindow();
        if (!liveFg || (ignoreOwn && IsOwnWindow(liveFg))) return;
        HWND liveRep = NormalizeForeground(liveFg);
        if (liveFg != hwnd && liveRep != rep &&
            g_observedForeground.hwnd != nullptr && liveRep == g_observedForeground.hwnd) {
            g_log.HealthLog("mru ignored stale foreground raw=" + FormatHexPtr(hwnd) +
                            " rep=" + FormatHexPtr(rep) + " live=" + FormatHexPtr(liveFg));
            ArmPendingForeground(hwnd, eventTime, ignoreOwn);
            return;
        }
    }
    ClearPendingForeground();
    g_lastReconciledRawForeground = nullptr;
    g_lastReconciledRepForeground = nullptr;
    mru_detail::ObserveForeground(mru_detail::CaptureForeground(eligible, eventTime));
}

inline bool HandleForegroundVisibilityTransition(HWND shownHwnd, HWND liveFg, uint32_t now, bool ignoreOwn = true) {
    if (g_exitRequested || g_session || g_committing || !shownHwnd || !liveFg || (ignoreOwn && IsOwnWindow(liveFg))) return false;
    if (!MatchesForegroundCandidate(shownHwnd, liveFg)) return false;
    if (g_pendingForeground.hwnd == nullptr && g_observedForeground.hwnd != nullptr &&
        (liveFg == g_observedForeground.hwnd ||
         (g_lastReconciledRawForeground == liveFg && g_observedForeground.hwnd == g_lastReconciledRepForeground))) {
        return false;
    }
    return mru_detail::ObserveLiveForegroundCandidate(liveFg, now, ignoreOwn);
}

inline void OnWindowBecameEligibleCandidate(HWND hwnd) {
    HandleForegroundVisibilityTransition(hwnd, GetForegroundWindow(), CurrentTick(), true);
}

inline bool HandleForegroundRecheck(HWND liveFg, uint32_t now, bool ignoreOwn = true) {
    if (g_exitRequested || g_session || g_committing || !g_pendingForeground.hwnd) {
        ClearPendingForeground();
        return false;
    }
    if (!liveFg || (ignoreOwn && IsOwnWindow(liveFg))) {
        ClearPendingForeground();
        return false;
    }
    if (mru_detail::ObserveLiveForegroundCandidate(liveFg, now, ignoreOwn)) {
        return true;
    }
    if (MatchesForegroundCandidate(g_pendingForeground.hwnd, liveFg) && g_pendingForeground.retriesRemaining > 0) {
        g_pendingForeground.retriesRemaining--;
        if (g_foregroundRecheckTimerControl) g_foregroundRecheckTimerControl(true, kForegroundRecheckRetryMs);
        return false;
    }
    ClearPendingForeground();
    return false;
}

inline void OnForegroundRecheckTimer() {
    if (g_foregroundRecheckTimerControl) g_foregroundRecheckTimerControl(false, 0);
    HandleForegroundRecheck(GetForegroundWindow(), CurrentTick());
}

inline void CALLBACK OnForegroundEvent(HWINEVENTHOOK, DWORD, HWND hwnd, LONG idObject, LONG idChild, DWORD, DWORD eventTime) {
    if (idObject != 0 || idChild != 0) return;
    HandleForegroundEvent(hwnd, eventTime, CurrentTick(), true, true);
}

inline void ReconcileForeground(bool force = false) {
    if (g_exitRequested || g_session || g_committing) return;
    HWND raw = GetForegroundWindow();
    if (!raw || IsOwnWindow(raw)) return;
    if (!force && raw == g_lastReconciledRawForeground && g_lastReconciledRepForeground != nullptr &&
        g_observedForeground.hwnd == g_lastReconciledRepForeground && !g_observedForeground.fromPoll) {
        return;
    }
    EligibleForeground eligible = ResolveEligibleForeground(raw, true);
    if (!eligible) return;
    g_lastReconciledRawForeground = raw;
    g_lastReconciledRepForeground = eligible.hwnd();
    ForegroundWindow current = mru_detail::CaptureForeground(eligible, CurrentTick());
    if (!current.hwnd) return;
    if (SameForegroundWindow(current, g_observedForeground)) {
        g_observedForeground.fromPoll = false;
        return;
    }
    mru_detail::ObserveForeground(current);
}

inline void InstallForegroundHook() {
    g_ignoreForegroundThrough = CurrentTick();
    g_hasForegroundWatermark = true;
    g_foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, nullptr,
                                       OnForegroundEvent, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    DWORD err = g_foregroundHook ? 0 : GetLastError();
    g_log.HealthLog(std::string("foreground hook installed=") + (g_foregroundHook ? "True" : "False") +
                    " error=" + std::to_string(err));
    SyncForegroundMru(GetForegroundWindow(), true);
}

inline void UninstallForegroundHook() {
    if (g_foregroundHook) {
        UnhookWinEvent(g_foregroundHook);
        g_foregroundHook = nullptr;
    }
}

inline void FinishForegroundHandoff(bool armWatermark = true) {
    if (armWatermark) {
        g_ignoreForegroundThrough = CurrentTick();
        g_hasForegroundWatermark = true;
    }
    g_committing = false;
    if (!armWatermark) ReconcileForeground(true);
}

inline bool WasRecentlyForeground(HWND hwnd) {
    uint32_t now = CurrentTick();
    if (g_observedForeground.hwnd == hwnd && IsOriginalWindow(g_observedForeground)) return true;
    std::wstring appId;
    bool checkedAppId = false;
    if (!g_observedForeground.appId.empty() && !IsOriginalWindow(g_observedForeground) &&
        static_cast<uint32_t>(now - g_observedForeground.tick) < kRecentlyForegroundMs) {
        appId = UwpAppId(hwnd);
        checkedAppId = true;
        if (EqualsOrdinalIgnoreCase(g_observedForeground.appId, appId)) return true;
    }
    for (const auto& entry : g_mru) {
        if (static_cast<uint32_t>(now - entry.tick) >= kRecentlyForegroundMs) break;
        if (entry.hwnd == hwnd && IsOriginalWindow(entry)) return true;
        if (entry.appId.empty() || IsOriginalWindow(entry)) continue;
        if (!checkedAppId) { appId = UwpAppId(hwnd); checkedAppId = true; }
        if (EqualsOrdinalIgnoreCase(entry.appId, appId)) return true;
    }
    return false;
}

inline void RankForegroundHistory(std::vector<AppEntry>& order) {
    if (g_mru.empty() || order.empty()) return;
    std::unordered_map<HWND, std::wstring> appIds;
    for (size_t i = 0; i < g_mru.size(); i++) {
        const auto& previous = g_mru[i];
        if (IsOriginalWindow(previous)) {
            AppEntry* exact = nullptr;
            for (auto& e : order) if (e.reprHwnd == previous.hwnd) { exact = &e; break; }
            if (!exact) {
                HWND norm = NormalizeForeground(previous.hwnd);
                if (norm && norm != previous.hwnd) {
                    for (auto& e : order) if (e.reprHwnd == norm) { exact = &e; break; }
                }
            }
            if (exact && exact->mru < 0) exact->mru = static_cast<int>(i);
            continue;
        }
        if (previous.appId.empty()) continue;
        AppEntry* replacement = nullptr;
        for (auto& e : order) {
            auto it = appIds.find(e.reprHwnd);
            std::wstring candidateId;
            if (it == appIds.end()) {
                candidateId = UwpAppId(e.reprHwnd);
                appIds[e.reprHwnd] = candidateId;
            } else {
                candidateId = it->second;
            }
            if (!EqualsOrdinalIgnoreCase(previous.appId, candidateId)) continue;
            if (replacement != nullptr) { replacement = nullptr; break; }
            replacement = &e;
        }
        if (replacement && replacement->mru < 0) replacement->mru = static_cast<int>(i);
    }
}

inline bool SortSessionEntries(HWND foreground, std::vector<AppEntry>& entries, bool foregroundWasObserved) {
    HWND pin = nullptr;
    for (const auto& e : entries) {
        if (e.reprHwnd == foreground) { pin = foreground; break; }
    }
    AppEntry* current = nullptr;
    if (pin) {
        for (auto& e : entries) if (e.reprHwnd == pin) { current = &e; break; }
    }

    HWND prevHwnd = nullptr;
    if (!foregroundWasObserved && current && !current->topmost) {
        int bestRank = INT_MAX;
        for (const auto& e : entries) {
            if (e.reprHwnd == current->reprHwnd || e.topmost || e.rank <= current->rank) continue;
            if (!prevHwnd || e.rank < bestRank) {
                prevHwnd = e.reprHwnd;
                bestRank = e.rank;
            }
        }
    }

    std::sort(entries.begin(), entries.end(), [&](const AppEntry& a, const AppEntry& b) {
        int ka = logic::AppSortKey(a, pin);
        int kb = logic::AppSortKey(b, pin);
        if (ka != kb) return ka < kb;
        return a.rank < b.rank;
    });

    if (prevHwnd) {
        auto it = std::find_if(entries.begin(), entries.end(), [&](const AppEntry& e) { return e.reprHwnd == prevHwnd; });
        if (it != entries.end() && entries.size() > 1) {
            AppEntry tmp = std::move(*it);
            entries.erase(it);
            entries.insert(entries.begin() + 1, std::move(tmp));
        }
    }
    return pin != nullptr;
}

} // namespace apphopper
