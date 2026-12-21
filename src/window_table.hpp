#pragma once

#include "logic.hpp"

namespace apphopper {

inline constexpr const wchar_t* kClassCoreWindow = L"Windows.UI.Core.CoreWindow";
inline constexpr const wchar_t* kClassAppFrame = L"ApplicationFrameWindow";

struct PidExeCacheEntry {
    uint64_t creationTime = 0;
    std::wstring exe;
    int64_t lastVerifiedMs = 0;
};

struct TrackedWindow {
    HWND hwnd = nullptr;
    DWORD pid = 0;
    DWORD tid = 0;
    std::wstring className;
    std::wstring exe;
    int cloak = 0;
    bool cloakValid = false;
    bool onCurrentDesktop = true;
    bool desktopValid = false;
    int epoch = 0;
    std::wstring title;
    bool titleDirty = true;
    int64_t verifiedAtMs = 0;
};

inline constexpr size_t kMaxPidExeCacheEntries = 512;

inline ComPtr<IVirtualDesktopManager> g_vdm;
inline std::unordered_map<DWORD, PidExeCacheEntry> g_pidExeCache;
inline std::deque<DWORD> g_pidExeCacheOrder;
inline std::unordered_map<HWND, TrackedWindow> g_windowTable;
inline HWINEVENTHOOK g_windowEventHooks[4] = {};
inline bool g_windowEventsInstalled = false;
inline int g_windowStateEpoch = 0;
inline std::unordered_map<HWND, std::wstring> g_exeMemo;
inline bool g_exeMemoActive = false;

// Forward declaration from mru.hpp
bool WasRecentlyForeground(HWND hwnd);

inline void InitVirtualDesktopManager() {
    if (g_vdm) return;
    CoCreateInstance(CLSID_VirtualDesktopManager, nullptr, CLSCTX_ALL,
                     IID_IVirtualDesktopManager, g_vdm.PutVoid());
}

inline bool IsVdmRpcDisconnected(HRESULT hr) {
    return hr == static_cast<HRESULT>(0x800706BAL) ||
           hr == static_cast<HRESULT>(0x80010108L) ||
           hr == static_cast<HRESULT>(0x800706BEL);
}

inline bool OnCurrentDesktop(HWND hwnd, bool fallback = true) {
    if (!g_vdm) InitVirtualDesktopManager();
    if (!g_vdm) return fallback;
    BOOL on = FALSE;
    HRESULT hr = g_vdm->IsWindowOnCurrentVirtualDesktop(hwnd, &on);
    if (IsVdmRpcDisconnected(hr)) {
        g_vdm.Reset();
        InitVirtualDesktopManager();
        if (g_vdm) hr = g_vdm->IsWindowOnCurrentVirtualDesktop(hwnd, &on);
    }
    if (FAILED(hr)) return fallback;
    return on != FALSE;
}

inline std::wstring ClassNameOfRaw(HWND hwnd) {
    wchar_t buf[128];
    int n = GetClassNameW(hwnd, buf, 128);
    return n > 0 ? std::wstring(buf, static_cast<size_t>(n)) : std::wstring{};
}

inline TrackedWindow* TrackWindowEntry(HWND hwnd) {
    if (!hwnd) return nullptr;
    DWORD pid = 0;
    DWORD tid = GetWindowThreadProcessId(hwnd, &pid);
    if (tid == 0 || pid == 0) return nullptr;
    auto it = g_windowTable.find(hwnd);
    if (it == g_windowTable.end() || it->second.pid != pid || it->second.tid != tid) {
        TrackedWindow tw;
        tw.hwnd = hwnd;
        tw.pid = pid;
        tw.tid = tid;
        tw.titleDirty = true;
        auto [ins, _] = g_windowTable.insert_or_assign(hwnd, std::move(tw));
        return &ins->second;
    }
    return &it->second;
}

inline std::wstring ClassNameOf(HWND hwnd) {
    auto it = g_windowTable.find(hwnd);
    if (it != g_windowTable.end() && !it->second.className.empty()) {
        DWORD pid = 0;
        DWORD tid = GetWindowThreadProcessId(hwnd, &pid);
        if (tid == it->second.tid && pid == it->second.pid) return it->second.className;
    }
    std::wstring cn = ClassNameOfRaw(hwnd);
    if (it != g_windowTable.end() && it->second.className.empty()) {
        it->second.className = cn;
    }
    return cn;
}

inline std::wstring GetWindowTitle(HWND hwnd) {
    wchar_t buf[256];
    int n = GetWindowTextW(hwnd, buf, 256);
    return n > 0 ? std::wstring(buf, static_cast<size_t>(n)) : std::wstring{};
}

inline std::wstring ExePathOfPidCached(DWORD pid, bool trustedLiveWindow) {
    if (pid == 0) return {};
    if (trustedLiveWindow) {
        auto it = g_pidExeCache.find(pid);
        if (it != g_pidExeCache.end() && !it->second.exe.empty()) return it->second.exe;
    }
    HandleGuard h(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
    if (!h.Valid()) {
        g_pidExeCache.erase(pid);
        return {};
    }
    FILETIME ftCreate{}, ftExit{}, ftKernel{}, ftUser{};
    bool hasTimes = GetProcessTimes(h.h, &ftCreate, &ftExit, &ftKernel, &ftUser) != FALSE;
    uint64_t creation = (static_cast<uint64_t>(ftCreate.dwHighDateTime) << 32) | ftCreate.dwLowDateTime;
    int64_t nowMs = QpcToMs(QpcNow());
    if (hasTimes) {
        auto it = g_pidExeCache.find(pid);
        if (it != g_pidExeCache.end() && it->second.creationTime == creation) {
            it->second.lastVerifiedMs = nowMs;
            return it->second.exe;
        }
    }
    wchar_t buf[1024];
    DWORD size = 1024;
    std::wstring exe;
    if (QueryFullProcessImageNameW(h.h, 0, buf, &size) && size > 0) {
        exe.assign(buf, size);
    }
    if (!exe.empty() && hasTimes) {
        if (g_pidExeCache.find(pid) == g_pidExeCache.end()) {
            while (g_pidExeCache.size() >= kMaxPidExeCacheEntries && !g_pidExeCacheOrder.empty()) {
                DWORD oldPid = g_pidExeCacheOrder.front();
                g_pidExeCacheOrder.pop_front();
                g_pidExeCache.erase(oldPid);
            }
            g_pidExeCacheOrder.push_back(pid);
        }
        g_pidExeCache[pid] = PidExeCacheEntry{creation, exe, nowMs};
    }
    return exe;
}

inline std::wstring AppIdOfProcess(DWORD pid) {
    if (pid == 0) return {};
    HandleGuard h(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
    if (!h.Valid()) return {};
    UINT32 len = 256;
    wchar_t buf[256];
    LONG rc = GetApplicationUserModelId(h.h, &len, buf);
    if (rc != ERROR_SUCCESS || len <= 1) return {};
    return std::wstring(buf, len - 1);
}

inline HWND FindUniqueChildCoreWindow(HWND frame, DWORD hostPid) {
    struct Ctx {
        DWORD hostPid;
        HWND found = nullptr;
        int count = 0;
    } ctx{hostPid};
    EnumChildWindows(frame, [](HWND h, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        wchar_t cls[64];
        int n = GetClassNameW(h, cls, 64);
        if (n <= 0 || std::wstring_view(cls, static_cast<size_t>(n)) != kClassCoreWindow) return TRUE;
        DWORD pid = 0;
        GetWindowThreadProcessId(h, &pid);
        if (pid == 0 || pid == c->hostPid) return TRUE;
        c->found = h;
        c->count++;
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));
    return ctx.count == 1 ? ctx.found : nullptr;
}

inline HWND FindTopLevelCoreWindowByTitle(const std::wstring& title, DWORD excludedPid) {
    if (title.empty()) return nullptr;
    struct Ctx {
        const std::wstring* title;
        DWORD excludedPid;
        HWND found = nullptr;
        int count = 0;
    } ctx{&title, excludedPid};
    EnumWindows([](HWND h, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        wchar_t cls[64];
        int n = GetClassNameW(h, cls, 64);
        if (n <= 0 || std::wstring_view(cls, static_cast<size_t>(n)) != kClassCoreWindow) return TRUE;
        if (GetWindowTitle(h) != *c->title) return TRUE;
        DWORD pid = 0;
        GetWindowThreadProcessId(h, &pid);
        if (pid == 0 || pid == c->excludedPid) return TRUE;
        c->found = h;
        c->count++;
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));
    return ctx.count == 1 ? ctx.found : nullptr;
}

inline HWND UwpCoreWindowOf(HWND frame) {
    DWORD hostPid = 0;
    GetWindowThreadProcessId(frame, &hostPid);
    HWND child = FindUniqueChildCoreWindow(frame, hostPid);
    if (child) return child;
    return FindTopLevelCoreWindowByTitle(GetWindowTitle(frame), hostPid);
}

inline HWND UwpFrameOf(HWND coreWindow) {
    HWND p = GetParent(coreWindow);
    if (p && ClassNameOf(p) == kClassAppFrame) return p;
    std::wstring title = GetWindowTitle(coreWindow);
    if (title.empty()) return nullptr;
    struct Ctx {
        const std::wstring* title;
        HWND found = nullptr;
        int count = 0;
    } ctx{&title};
    EnumWindows([](HWND h, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        if (ClassNameOf(h) != kClassAppFrame) return TRUE;
        if (GetWindowTitle(h) != *c->title) return TRUE;
        c->found = h;
        c->count++;
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));
    return ctx.count == 1 ? ctx.found : nullptr;
}

inline std::wstring UwpAppId(HWND frame) {
    if (!frame || ClassNameOf(frame) != kClassAppFrame) return {};
    HWND core = UwpCoreWindowOf(frame);
    if (!core) return {};
    DWORD pid = 0;
    GetWindowThreadProcessId(core, &pid);
    return AppIdOfProcess(pid);
}

inline std::wstring WindowExeCore(HWND hwnd) {
    DWORD pid = 0;
    DWORD tid = GetWindowThreadProcessId(hwnd, &pid);
    if (pid == 0 || tid == 0) return {};
    auto it = g_windowTable.find(hwnd);
    bool trackedMatch = (it != g_windowTable.end() && it->second.pid == pid && it->second.tid == tid);
    if (trackedMatch && !it->second.exe.empty() && it->second.className != kClassAppFrame) {
        return it->second.exe;
    }
    std::wstring exe = ExePathOfPidCached(pid, trackedMatch);
    if (!exe.empty() && EndsWithOrdinalIgnoreCase(exe, L"applicationframehost.exe")) {
        HWND child = UwpCoreWindowOf(hwnd);
        if (child) {
            DWORD cpid = 0;
            GetWindowThreadProcessId(child, &cpid);
            std::wstring cexe = ExePathOfPidCached(cpid, false);
            if (!cexe.empty()) return cexe;
        }
        return {};
    }
    if (trackedMatch && !exe.empty()) it->second.exe = exe;
    return exe;
}

inline std::wstring WindowExe(HWND hwnd) {
    if (!g_exeMemoActive) return WindowExeCore(hwnd);
    auto it = g_exeMemo.find(hwnd);
    if (it != g_exeMemo.end()) return it->second;
    std::wstring exe = WindowExeCore(hwnd);
    g_exeMemo[hwnd] = exe;
    return exe;
}

inline HWND OwnerChainRoot(HWND hwnd) {
    HWND root = hwnd;
    for (int hops = 0; hops < 32; hops++) {
        HWND o = GetWindow(root, GW_OWNER);
        if (!o) break;
        root = o;
    }
    return root;
}

inline HWND OwnerChainRepresentative(HWND hwnd) {
    HWND walk = OwnerChainRoot(hwnd);
    for (int hops = 0; hops < 32; hops++) {
        HWND pop = GetLastActivePopup(walk);
        if (!pop || pop == walk) break;
        if (IsWindowVisible(pop)) break;
        walk = pop;
    }
    return walk;
}

inline HWND RepresentativeOf(HWND hwnd) {
    if (ClassNameOf(hwnd) == kClassCoreWindow) {
        HWND frame = UwpFrameOf(hwnd);
        if (frame) hwnd = frame;
    }
    return OwnerChainRepresentative(hwnd);
}

inline int WindowCloak(HWND hwnd) {
    int cloak = 0;
    return SUCCEEDED(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloak, sizeof(cloak))) ? cloak : 0;
}

inline bool IsCloaked(HWND hwnd) {
    return WindowCloak(hwnd) != 0;
}

inline bool IsCloakedCached(HWND hwnd) {
    if (g_windowEventsInstalled) {
        auto it = g_windowTable.find(hwnd);
        if (it != g_windowTable.end() && it->second.cloakValid && it->second.epoch == g_windowStateEpoch) {
            return it->second.cloak != 0;
        }
    }
    return IsCloaked(hwnd);
}

inline bool HasDisqualifyingCloak(HWND hwnd) {
    int cloak = WindowCloak(hwnd);
    if (cloak == 0) return false;
    if (cloak != DWM_CLOAKED_SHELL && ClassNameOf(hwnd) != kClassAppFrame) return true;
    return !WasRecentlyForeground(hwnd) || !OnCurrentDesktop(hwnd, false);
}

inline bool IsAlphaInvisible(HWND hwnd) {
    LONG ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
    if ((ex & WS_EX_LAYERED) == 0) return false;
    COLORREF cr = 0;
    BYTE alpha = 255;
    DWORD flags = 0;
    if (!GetLayeredWindowAttributes(hwnd, &cr, &alpha, &flags)) return false;
    return (flags & LWA_ALPHA) != 0 && alpha == 0;
}

inline const char* AltTabIneligibleIgnoreChain(HWND hwnd) {
    if (!IsWindowVisible(hwnd)) return "invisible";
    LONG ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
    if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return "toolwindow";
    RECT rc{};
    if (!GetWindowRect(hwnd, &rc) || (rc.right - rc.left) <= 1 || (rc.bottom - rc.top) <= 1) return "tiny";

    TrackedWindow* tw = TrackWindowEntry(hwnd);
    std::wstring cn = (tw && !tw->className.empty()) ? tw->className : ClassNameOfRaw(hwnd);
    if (tw && tw->className.empty()) tw->className = cn;
    if (cn == kClassCoreWindow) return "corewindow";
    if (cn == L"#32769" || cn == L"Progman" || cn == L"WorkerW") return "desktop";

    int64_t nowMs = QpcToMs(QpcNow());
    bool cacheFresh = g_windowEventsInstalled && tw && tw->epoch == g_windowStateEpoch && (nowMs - tw->verifiedAtMs) < 60000;

    if (!(cacheFresh && tw->cloakValid && tw->cloak == 0)) {
        int cloak = WindowCloak(hwnd);
        if (tw) {
            tw->cloak = cloak;
            tw->cloakValid = true;
            tw->epoch = g_windowStateEpoch;
            tw->verifiedAtMs = nowMs;
        }
        if (cloak != 0) {
            if (cloak != DWM_CLOAKED_SHELL && cn != kClassAppFrame) return "cloaked";
            if (!WasRecentlyForeground(hwnd) || !OnCurrentDesktop(hwnd, false)) return "cloaked";
        }
    }

    if (IsAlphaInvisible(hwnd)) return "alpha-0";

    std::wstring title;
    if (g_windowEventsInstalled && tw && !tw->titleDirty) {
        title = tw->title;
    } else {
        title = GetWindowTitle(hwnd);
        if (tw) { tw->title = title; tw->titleDirty = false; }
    }
    if (title == L"Windows Input Experience") return "input-experience";

    bool onCur = true;
    if (cacheFresh && tw->desktopValid && (tw->onCurrentDesktop || hwnd != GetForegroundWindow())) {
        onCur = tw->onCurrentDesktop;
    } else {
        onCur = OnCurrentDesktop(hwnd);
        if (tw) {
            tw->onCurrentDesktop = onCur;
            tw->desktopValid = true;
            tw->epoch = g_windowStateEpoch;
            tw->verifiedAtMs = nowMs;
        }
    }
    if (!onCur) return "other-desktop";

    if (WindowExe(hwnd).empty()) return "no-exe";
    return nullptr;
}

inline const char* EligibilityMemoized(HWND hwnd, std::unordered_map<HWND, const char*>& memo) {
    auto it = memo.find(hwnd);
    if (it != memo.end()) return it->second;
    const char* why = AltTabIneligibleIgnoreChain(hwnd);
    if (why) { memo[hwnd] = why; return why; }

    HWND root = OwnerChainRoot(hwnd);
    const char* verdict = nullptr;
    if (root != hwnd) {
        auto rit = memo.find(root);
        const char* rootWhy = nullptr;
        if (rit != memo.end()) {
            rootWhy = rit->second;
        } else {
            rootWhy = AltTabIneligibleIgnoreChain(root);
            memo[root] = rootWhy;
        }
        verdict = (rootWhy == nullptr) ? "owned-popup" : nullptr;
    }
    memo[hwnd] = verdict;
    return verdict;
}

inline const char* AltTabIneligibilityReason(HWND hwnd) {
    std::unordered_map<HWND, const char*> memo;
    return EligibilityMemoized(hwnd, memo);
}

inline HWND EntryHandleForForeground(HWND fg) {
    if (!fg) return nullptr;
    HWND root = OwnerChainRoot(fg);
    if (!root || root == fg) return fg;
    if (AltTabIneligibilityReason(fg) == nullptr) return fg;
    return AltTabIneligibilityReason(root) == nullptr ? root : fg;
}

inline HWND NormalizeForeground(HWND raw) {
    if (!raw) return nullptr;
    HWND fg = RepresentativeOf(raw);
    if (!fg || !IsWindowVisible(fg)) fg = raw;
    return EntryHandleForForeground(fg);
}

inline bool IsShellDesktopOrTaskbar(HWND hwnd) {
    if (!hwnd) return false;
    std::wstring cn = ClassNameOf(hwnd);
    return cn == L"Shell_TrayWnd" || cn == L"Shell_SecondaryTrayWnd"
        || cn == L"Progman" || cn == L"WorkerW" || cn == L"#32769"
        || cn == L"NotifyIconOverflowWindow"
        || cn == L"TopLevelWindowForOverflowXamlIsland"
        || cn == L"TaskListThumbnailWnd";
}

inline void PruneWindowTable() {
    if (g_windowTable.size() <= 256) return;
    for (auto it = g_windowTable.begin(); it != g_windowTable.end();) {
        if (!IsWindow(it->first)) it = g_windowTable.erase(it);
        else ++it;
    }
}

// Forward declaration from mru.hpp
void OnWindowBecameEligibleCandidate(HWND hwnd);

inline void CALLBACK OnWindowEvent(HWINEVENTHOOK, DWORD eventType, HWND hwnd, LONG idObject, LONG idChild, DWORD, DWORD) {
    if (eventType == EVENT_SYSTEM_DESKTOPSWITCH) {
        g_windowStateEpoch++;
        return;
    }
    if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || !hwnd) return;
    if (eventType == EVENT_OBJECT_DESTROY) {
        g_windowTable.erase(hwnd);
        return;
    }
    auto it = g_windowTable.find(hwnd);
    if (it != g_windowTable.end()) {
        TrackedWindow& tw = it->second;
        if (eventType == EVENT_OBJECT_NAMECHANGE) {
            tw.titleDirty = true;
        } else if (eventType == EVENT_OBJECT_HIDE) {
            tw.cloakValid = false;
            tw.desktopValid = false;
        } else if (eventType == EVENT_OBJECT_CREATE || eventType == EVENT_OBJECT_SHOW) {
            tw.cloakValid = false;
            tw.desktopValid = false;
            tw.titleDirty = true;
        } else if (eventType == EVENT_OBJECT_CLOAKED || eventType == EVENT_OBJECT_UNCLOAKED) {
            tw.cloakValid = false;
            tw.desktopValid = false;
            if (tw.className == kClassAppFrame) tw.exe.clear();
        }
    }
    if (eventType == EVENT_OBJECT_SHOW || eventType == EVENT_OBJECT_UNCLOAKED) {
        OnWindowBecameEligibleCandidate(hwnd);
    }
}

inline void InstallWindowEventHooks() {
    DWORD flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
    g_windowEventHooks[0] = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE, nullptr, OnWindowEvent, 0, 0, flags);
    g_windowEventHooks[1] = SetWinEventHook(EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE, nullptr, OnWindowEvent, 0, 0, flags);
    g_windowEventHooks[2] = SetWinEventHook(EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED, nullptr, OnWindowEvent, 0, 0, flags);
    g_windowEventHooks[3] = SetWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH, EVENT_SYSTEM_DESKTOPSWITCH, nullptr, OnWindowEvent, 0, 0, flags);
    g_windowEventsInstalled = g_windowEventHooks[0] && g_windowEventHooks[1] && g_windowEventHooks[2] && g_windowEventHooks[3];
    g_log.HealthLog(std::string("window event hooks installed=") + (g_windowEventsInstalled ? "True" : "False"));
}

inline void UninstallWindowEventHooks() {
    for (int i = 0; i < 4; i++) {
        if (g_windowEventHooks[i]) {
            UnhookWinEvent(g_windowEventHooks[i]);
            g_windowEventHooks[i] = nullptr;
        }
    }
    g_windowEventsInstalled = false;
}

// Forward declaration from mru.hpp
void RankForegroundHistory(std::vector<AppEntry>& order);

inline std::vector<AppEntry> EnumerateEntries(HWND currentHwnd, const std::wstring& currentExe) {
    g_exeMemo.clear();
    g_exeMemoActive = true;
    if (currentHwnd && !currentExe.empty()) g_exeMemo[currentHwnd] = currentExe;
    bool filterCurrentExe = (currentHwnd != nullptr) && !IsShellDesktopOrTaskbar(currentHwnd);

    struct Ctx {
        HWND currentHwnd;
        const std::wstring* currentExe;
        bool filterCurrentExe;
        std::vector<AppEntry> order;
        std::unordered_map<std::string, size_t> byKey;
        std::unordered_map<HWND, const char*> ignoreMemo;
        int rank = 0;
    } ctx{currentHwnd, &currentExe, filterCurrentExe};

    EnumWindows([](HWND hwnd, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        int myRank = c->rank++;
        const char* why = EligibilityMemoized(hwnd, c->ignoreMemo);
        if (why) {
            if (g_log.verbose) {
                g_log.Log("  skip " + FormatHexPtr(hwnd) + " [" + WideToUtf8(ClassNameOf(hwnd)) + "] \"" +
                          g_log.LogText(GetWindowTitle(hwnd)) + "\" - " + why);
            }
            return TRUE;
        }
        std::wstring exe = WindowExe(hwnd);
        if (c->filterCurrentExe && EqualsOrdinalIgnoreCase(exe, *c->currentExe) && hwnd != c->currentHwnd) {
            return TRUE;
        }
        LONG ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
        bool ownEntry = (ex & WS_EX_APPWINDOW) != 0 && GetWindow(hwnd, GW_OWNER) != nullptr;
        std::string key = WideToUtf8(exe) + "|" + FormatHexPtr(hwnd);
        if (c->byKey.find(key) == c->byKey.end()) {
            AppEntry e;
            e.exe = std::move(exe);
            e.key = key;
            e.reprHwnd = hwnd;
            e.rank = myRank;
            e.ownEntry = ownEntry;
            e.topmost = (ex & WS_EX_TOPMOST) != 0;

            auto twIt = g_windowTable.find(hwnd);
            if (g_windowEventsInstalled && twIt != g_windowTable.end() && !twIt->second.titleDirty) {
                e.title = twIt->second.title;
            } else {
                e.title = GetWindowTitle(hwnd);
                if (twIt != g_windowTable.end()) { twIt->second.title = e.title; twIt->second.titleDirty = false; }
            }
            if (ownEntry && g_log.logFile != INVALID_HANDLE_VALUE) {
                g_log.Log("  own entry (WS_EX_APPWINDOW) " + FormatHexPtr(hwnd) + " \"" + g_log.LogText(e.title) + "\"");
            }
            c->byKey[key] = c->order.size();
            c->order.push_back(std::move(e));
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));

    g_exeMemoActive = false;
    g_exeMemo.clear();
    RankForegroundHistory(ctx.order);
    PruneWindowTable();
    return ctx.order;
}

} // namespace apphopper
