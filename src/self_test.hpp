#pragma once

#include "app.hpp"
#include <filesystem>
#include <fstream>
#include <psapi.h>
#include <sstream>

namespace apphopper {

inline int g_testFailures = 0;

template <typename Fn>
inline void RunTest(const char* name, Fn&& fn) {
    try {
        fn();
        std::printf("PASS %s\n", name);
    } catch (const std::exception& ex) {
        g_testFailures++;
        std::printf("FAIL %s: %s\n", name, ex.what());
    }
}

inline void Check(bool cond, const char* msg) {
    if (!cond) throw std::runtime_error(msg);
}

inline HWND CreateTestWindow(int x, int y, int w, int h, HWND owner = nullptr, bool show = true, bool activate = false) {
    static const wchar_t* kTestClass = L"AppHopperTestWin";
    static bool registered = false;
    if (!registered) {
        WNDCLASSEXW wc{sizeof(wc)};
        wc.lpfnWndProc = DefWindowProcW;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = kTestClass;
        RegisterClassExW(&wc);
        registered = true;
    }
    HWND hw = CreateWindowExW(0, kTestClass, L"TestWin", WS_OVERLAPPEDWINDOW,
                              x, y, w, h, owner, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (hw && show) ShowWindow(hw, activate ? SW_SHOW : SW_SHOWNOACTIVATE);
    return hw;
}

template <typename Fn>
inline void ReportBench(const char* name, int n, Fn&& fn, const std::string& extra = {}) {
    std::vector<int64_t> samples(static_cast<size_t>(n));
    for (int i = 0; i < n; i++) {
        int64_t t0 = QpcNow();
        fn(i);
        samples[static_cast<size_t>(i)] = QpcNow() - t0;
    }
    std::sort(samples.begin(), samples.end());
    int64_t p50 = QpcToUs(samples[static_cast<size_t>(n / 2)]);
    int64_t p95 = QpcToUs(samples[static_cast<size_t>(std::min(n - 1, static_cast<int>(n * 0.95)))]);
    int64_t p99 = QpcToUs(samples[static_cast<size_t>(std::min(n - 1, static_cast<int>(n * 0.99)))]);
    std::printf("%s x%d p50=%lldus p95=%lldus p99=%lldus%s%s\n",
                name, n, static_cast<long long>(p50), static_cast<long long>(p95), static_cast<long long>(p99),
                extra.empty() ? "" : " ", extra.c_str());
}

inline std::string ReadRepoTextFile(const std::wstring& relPath) {
    std::filesystem::path p1 = std::filesystem::path(DirectoryOf(ExecutablePath())) / relPath;
    std::ifstream f(p1, std::ios::binary);
    if (!f.is_open()) {
        std::filesystem::path p2(relPath);
        f.open(p2, std::ios::binary);
    }
    if (!f.is_open()) return {};
    std::ostringstream ss;
    ss << f.rdbuf();
    return ss.str();
}

inline std::string CheckMruSourceInvariants(const std::string& mruSrc) {
    if (mruSrc.find("CaptureForeground(EligibleForeground ") == std::string::npos) {
        return "src/mru.hpp: CaptureForeground must accept EligibleForeground (not raw HWND)";
    }
    if (mruSrc.find("CaptureForeground(HWND") != std::string::npos) {
        return "src/mru.hpp: CaptureForeground must not accept raw HWND";
    }
    auto checkNoRawNormalize = [&](const char* fnSig, const char* allowedExpr) -> std::string {
        size_t pos = mruSrc.find(fnSig);
        if (pos == std::string::npos) return std::string("src/mru.hpp: missing ") + fnSig;
        size_t end = mruSrc.find("\ninline ", pos + 10);
        std::string body = (end == std::string::npos) ? mruSrc.substr(pos) : mruSrc.substr(pos, end - pos);
        size_t searchFrom = 0;
        while (true) {
            size_t hit = body.find("NormalizeForeground(", searchFrom);
            if (hit == std::string::npos) break;
            size_t lineStart = body.rfind('\n', hit);
            size_t lineEnd = body.find('\n', hit);
            std::string line = body.substr(lineStart == std::string::npos ? 0 : lineStart + 1,
                                           lineEnd == std::string::npos ? std::string::npos : lineEnd - (lineStart == std::string::npos ? 0 : lineStart + 1));
            bool okAllowed = (allowedExpr && line.find(allowedExpr) != std::string::npos);
            if (!okAllowed) {
                return std::string("src/mru.hpp: ") + fnSig + " must route through ResolveEligibleForeground() instead of NormalizeForeground()";
            }
            searchFrom = hit + 20;
        }
        return {};
    };
    if (auto err = checkNoRawNormalize("inline void HandleForegroundEvent(", "NormalizeForeground(liveFg)"); !err.empty()) return err;
    if (auto err = checkNoRawNormalize("inline void ReconcileForeground(", nullptr); !err.empty()) return err;
    if (auto err = checkNoRawNormalize("inline bool SyncForegroundMru(", nullptr); !err.empty()) return err;
    if (auto err = checkNoRawNormalize("inline void InstallForegroundHook(", nullptr); !err.empty()) return err;
    if (auto err = checkNoRawNormalize("inline bool HandleForegroundVisibilityTransition(", nullptr); !err.empty()) return err;
    if (auto err = checkNoRawNormalize("inline bool HandleForegroundRecheck(", nullptr); !err.empty()) return err;

    auto requireCall = [&](const char* fnSig, const char* requiredExpr, const char* msg) -> std::string {
        size_t pos = mruSrc.find(fnSig);
        if (pos == std::string::npos) return std::string("src/mru.hpp: missing ") + fnSig;
        size_t end = mruSrc.find("\ninline ", pos + 10);
        std::string body = (end == std::string::npos) ? mruSrc.substr(pos) : mruSrc.substr(pos, end - pos);
        if (body.find(requiredExpr) == std::string::npos) return msg;
        return {};
    };
    if (auto err = requireCall("inline void HandleForegroundEvent(", "ArmPendingForeground(",
                               "src/mru.hpp: HandleForegroundEvent must call ArmPendingForeground() on transient rejection"); !err.empty()) return err;
    if (auto err = requireCall("inline bool ObserveLiveForegroundCandidate(", "ResolveEligibleForeground(",
                               "src/mru.hpp: ObserveLiveForegroundCandidate must route through ResolveEligibleForeground()"); !err.empty()) return err;
    return {};
}

inline std::string CheckWindowTableMruBridgeInvariants(const std::string& wtSrc) {
    size_t evPos = wtSrc.find("inline void CALLBACK OnWindowEvent(");
    if (evPos == std::string::npos) return "src/window_table.hpp: missing OnWindowEvent";
    size_t evEnd = wtSrc.find("\ninline ", evPos + 10);
    std::string evBody = (evEnd == std::string::npos) ? wtSrc.substr(evPos) : wtSrc.substr(evPos, evEnd - evPos);

    if (evBody.find("if (it == g_windowTable.end()) return;") != std::string::npos) {
        return "src/window_table.hpp: OnWindowEvent must not early-return on g_windowTable cache miss before calling OnWindowBecameEligibleCandidate()";
    }
    if (evBody.find("OnWindowBecameEligibleCandidate(") == std::string::npos) {
        return "src/window_table.hpp: OnWindowEvent must call OnWindowBecameEligibleCandidate() on SHOW/UNCLOAKED events";
    }

    size_t eligPos = wtSrc.find("inline const char* AltTabIneligibleIgnoreChain(");
    if (eligPos == std::string::npos) return "src/window_table.hpp: missing AltTabIneligibleIgnoreChain";
    size_t eligEnd = wtSrc.find("\ninline ", eligPos + 10);
    std::string eligBody = (eligEnd == std::string::npos) ? wtSrc.substr(eligPos) : wtSrc.substr(eligPos, eligEnd - eligPos);
    if (eligBody.find("tw->onCurrentDesktop || hwnd != GetForegroundWindow()") == std::string::npos) {
        return "src/window_table.hpp: AltTabIneligibleIgnoreChain must not reuse cached negative onCurrentDesktop for the live foreground window";
    }
    return {};
}

inline std::string CheckZOrderSourceInvariants(const std::string& filename, const std::string& src) {
    std::istringstream iss(src);
    std::string line;
    int lineNo = 0;
    while (std::getline(iss, line)) {
        lineNo++;
        if (line.find("DeferWindowPos(") != std::string::npos &&
            line.find("BeginDeferWindowPos(") == std::string::npos &&
            line.find("EndDeferWindowPos(") == std::string::npos) {
            bool hasNoZOrder = (line.find("SWP_NOZORDER") != std::string::npos) ||
                               ((line.find("showFlags") != std::string::npos || line.find("kHideFlags") != std::string::npos) &&
                                src.find("SWP_NOZORDER") != std::string::npos);
            if (line.find("HWND_TOP") != std::string::npos || line.find("HWND_NOTOPMOST") != std::string::npos ||
                line.find("nullptr") == std::string::npos || !hasNoZOrder) {
                return filename + ":" + std::to_string(lineNo) +
                       ": DeferWindowPos must not alter Z-order; pass nullptr + SWP_NOZORDER and use OverlayRenderer::PromoteOverlayTopmost()";
            }
        }
        if (filename != "src\\renderer.hpp" && line.find("SetWindowPos(") != std::string::npos &&
            (line.find("panelHwnd") != std::string::npos || line.find("chromeHwnd") != std::string::npos)) {
            return filename + ":" + std::to_string(lineNo) +
                   ": Do not call SetWindowPos on overlay windows outside src/renderer.hpp; use g_renderer.PromoteOverlayTopmost()";
        }
        if (filename == "src\\renderer.hpp" &&
            line.find("SetWindowPos(chromeHwnd, HWND_TOPMOST") != std::string::npos &&
            line.find("SWP_NOOWNERZORDER") == std::string::npos) {
            return filename + ":" + std::to_string(lineNo) +
                   ": chromeHwnd HWND_TOPMOST must include SWP_NOOWNERZORDER via PromoteOverlayTopmost()";
        }
    }
    return {};
}

inline std::string CheckUIAccessInstallContract(const std::string& ps1Src, const std::string& manifestSrc) {
    if (manifestSrc.find("uiAccess=\"true\"") == std::string::npos) return {};
    if (ps1Src.find("<Command>$InstalledExe</Command>") != std::string::npos) {
        return "install-uiaccess.ps1: direct <Command>$InstalledExe</Command> fails with 0x800702E4 on uiAccess=true; use rundll32.exe shell32.dll,ShellExec_RunDLL";
    }
    if (ps1Src.find("Win32_Process") != std::string::npos && ps1Src.find("MethodName Create") != std::string::npos) {
        return "install-uiaccess.ps1: Win32_Process.Create fails on uiAccess=true; use Start-Process";
    }
    size_t tStart = ps1Src.find("<Task ");
    size_t tEnd = (tStart == std::string::npos) ? std::string::npos : ps1Src.find("</Task>", tStart);
    if (tStart == std::string::npos || tEnd == std::string::npos) {
        return "install-uiaccess.ps1: missing <Task>...</Task> XML template";
    }
    std::string xmlTpl = ps1Src.substr(tStart, (tEnd + 7) - tStart);
    auto replaceAll = [](std::string& s, const std::string& from, const std::string& to) {
        size_t pos = 0;
        while ((pos = s.find(from, pos)) != std::string::npos) {
            s.replace(pos, from.size(), to);
            pos += to.size();
        }
    };
    std::wstring testSid = L"S-1-5-21-1000-2000-3000-1001";
    std::wstring testExe = L"C:\\Program Files\\AppHopper\\AppHopper.exe";
    replaceAll(xmlTpl, "$UserSid", WideToUtf8(testSid));
    replaceAll(xmlTpl, "$([Security.SecurityElement]::Escape($Rundll32))", WideToUtf8(SystemRundll32Path()));
    replaceAll(xmlTpl, "$([Security.SecurityElement]::Escape($LauncherArgs))", WideToUtf8(BuildUIAccessLauncherArgs(testExe)));
    replaceAll(xmlTpl, "$([Security.SecurityElement]::Escape($InstallDir))", WideToUtf8(DirectoryOf(testExe)));

    int wLen = MultiByteToWideChar(CP_UTF8, 0, xmlTpl.c_str(), static_cast<int>(xmlTpl.size()), nullptr, 0);
    std::wstring renderedXml(static_cast<size_t>(wLen), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, xmlTpl.c_str(), static_cast<int>(xmlTpl.size()), renderedXml.data(), wLen);

    if (!StartupTaskXmlMatches(renderedXml, testExe, testSid, true)) {
        return "install-uiaccess.ps1 Task XML drifted from src/autostart.hpp StartupTaskXmlMatches(..., uiAccess=true)";
    }
    return {};
}

inline int RunSelfTests() {
    setvbuf(stdout, nullptr, _IONBF, 0);
    g_testFailures = 0;
    InitVirtualDesktopManager();

    RunTest("update versions compare numerically and reject prerelease tags", [] {
        updates::Version v10{}, v9{}, v13a{}, v13b{}, bad{};
        Check(updates::ParseVersion("v1.10", v10) && updates::ParseVersion("1.9.9", v9) && v10 > v9, "version comparison failed");
        Check(updates::ParseVersion("v1.3", v13a) && updates::ParseVersion("1.3.0.0", v13b) && v13a == v13b, "equivalent versions differed");
        Check(!updates::ParseVersion("v1.3-rc1", bad), "prerelease version accepted");
    });

    RunTest("update metadata rejects untrusted assets and missing integrity", [] {
        std::string url = "https://github.com/informalgit/AppHopper/releases/download/v2.0/AppHopper.exe";
        std::string hash(64, 'a');
        std::string good = "{\"draft\":false,\"prerelease\":false,\"tag_name\":\"v2.0\",\"assets\":["
                           "{\"name\":\"AppHopper.exe\",\"size\":71680,\"digest\":\"sha256:" + hash +
                           "\",\"browser_download_url\":\"" + url + "\"}]}";
        updates::Release rel{};
        Check(updates::ParseRelease(good, rel) && rel.size == 71680, "valid release rejected");
        std::string badUrl = good;
        badUrl.replace(badUrl.find(url), url.size(), "https://example.com/AppHopper.exe");
        Check(!updates::ParseRelease(badUrl, rel), "untrusted url accepted");
        std::string badDraft = good;
        badDraft.replace(badDraft.find("\"draft\":false"), 13, "\"draft\":true");
        Check(!updates::ParseRelease(badDraft, rel), "draft accepted");
    });

    RunTest("layout, cropping, paging, and ordering", [] {
        logic::OverlayLayout L{};
        RECT work{0, 0, 1920, 1080};
        logic::ComputeLayout(work, 8, 1.0, L);
        Check(L.cols == 6 && L.rows == 2 && L.pageSize == 8, "8-card layout mismatch");
        Check(logic::PageStartFor(7, 8, L.pageSize) == 0, "pageStart mismatch");
        Check(logic::InitialIndex(5, false, true) == 1, "InitialIndex forward pinned mismatch");
        Check(logic::InitialIndex(5, true, true) == 4, "InitialIndex reverse mismatch");
        Check(logic::InitialIndex(1, false, true) == 0, "InitialIndex single entry mismatch");
        Check(logic::ShouldCaptureTab(true, false, false), "plain Alt+Tab not captured");
        Check(!logic::ShouldCaptureTab(true, true, false), "Ctrl+Alt+Tab captured");
        Check(!logic::ShouldCaptureTab(true, false, true), "Win+Tab captured");
    });

    RunTest("MRU history, unobserved Z-order fallback, ineligible filtering, and shell desktop", [] {
        auto savedMru = g_mru;
        auto savedObs = g_observedForeground;
        bool savedWm = g_hasForegroundWatermark;
        HWND a = CreateTestWindow(40, 40, 200, 100, nullptr, true);
        HWND b = CreateTestWindow(60, 60, 200, 100, nullptr, true);
        HWND hidden = CreateTestWindow(80, 80, 200, 100, nullptr, false);
        PumpMessagesOnce();
        try {
            Check(AltTabIneligibilityReason(hidden) != nullptr, "hidden window unexpectedly eligible");
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_hasForegroundWatermark = false;

            HandleForegroundEvent(a, 100, 100, false);
            HandleForegroundEvent(hidden, 200, 200, false);
            HandleForegroundEvent(hidden, 900, 900, false);
            Check(g_observedForeground.hwnd == RepresentativeOf(a), "ineligible event overwrote observed fg");
            HandleForegroundEvent(b, 1000, 1000, false);
            Check(g_observedForeground.hwnd == RepresentativeOf(b) && !g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(a),
                  "previous eligible window not pushed to MRU");
            SyncForegroundMru(hidden);
            Check(g_observedForeground.hwnd == RepresentativeOf(b), "SyncForegroundMru polluted by ineligible window");

            AppEntry pinned{reinterpret_cast<HWND>(1), L"", L"", nullptr, nullptr, 10, 0};
            AppEntry above{reinterpret_cast<HWND>(2), L"", L"", nullptr, nullptr, 4, -1};
            AppEntry realPrev{reinterpret_cast<HWND>(3), L"", L"", nullptr, nullptr, 12, 3};
            AppEntry stale{reinterpret_cast<HWND>(4), L"", L"", nullptr, nullptr, 20, 1};
            std::vector<AppEntry> entries{above, pinned, realPrev, stale};
            bool hasPin = SortSessionEntries(pinned.reprHwnd, entries, false);
            Check(entries[static_cast<size_t>(logic::InitialIndex(4, false, hasPin))].reprHwnd == realPrev.reprHwnd,
                  "unobserved Z-order fallback picked window above current");
            Check(IsShellDesktopOrTaskbar(GetDesktopWindow()), "desktop window not recognized");
            Check(!IsShellDesktopOrTaskbar(a), "normal window misclassified as shell");
        } catch (...) {
            DestroyWindow(hidden); DestroyWindow(b); DestroyWindow(a);
            g_mru = savedMru; g_observedForeground = savedObs; g_hasForegroundWatermark = savedWm;
            throw;
        }
        DestroyWindow(hidden); DestroyWindow(b); DestroyWindow(a);
        g_mru = savedMru; g_observedForeground = savedObs; g_hasForegroundWatermark = savedWm;
    });

    RunTest("MRU ignores ghost round-trip and hidden owned popup foreground", [] {
        auto savedMru = g_mru;
        auto savedObs = g_observedForeground;
        bool savedWm = g_hasForegroundWatermark;
        HWND a = CreateTestWindow(40, 40, 200, 100, nullptr, true);
        HWND b = CreateTestWindow(60, 60, 200, 100, nullptr, true);
        HWND c = CreateTestWindow(80, 80, 200, 100, nullptr, true);
        HWND ownedHidden = CreateTestWindow(100, 100, 120, 80, b, false);
        HWND ownedTool = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, L"STATIC", L"",
                                         WS_POPUP | WS_VISIBLE, 120, 120, 120, 80, b, nullptr,
                                         GetModuleHandleW(nullptr), nullptr);
        PumpMessagesOnce();
        for (int w = 0; w < 25 && (!OnCurrentDesktop(a) || !OnCurrentDesktop(b) || !OnCurrentDesktop(c)); w++) {
            Sleep(10);
            PumpMessagesOnce();
        }
        try {
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_hasForegroundWatermark = false;

            // 1. A -> B (50ms) -> A must ignore ghost round-trip B
            HandleForegroundEvent(a, 1000, 1000, false);
            HandleForegroundEvent(b, 2000, 2000, false);
            HandleForegroundEvent(a, 2050, 2050, false);
            bool bInMru = std::any_of(g_mru.begin(), g_mru.end(), [&](const ForegroundWindow& fw) {
                return fw.hwnd == RepresentativeOf(b);
            });
            if (!(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(a) && !bInMru)) {
                std::string diag = "ghost round-trip B polluted MRU: size=" + std::to_string(g_mru.size()) +
                                   " mru0=" + (g_mru.empty() ? "none" : FormatHexPtr(g_mru[0].hwnd)) +
                                   " repA=" + FormatHexPtr(RepresentativeOf(a)) +
                                   " repB=" + FormatHexPtr(RepresentativeOf(b)) +
                                   " obs=" + FormatHexPtr(g_observedForeground.hwnd) +
                                   " bInMru=" + (bInMru ? "1" : "0");
                throw std::runtime_error(diag);
            }

            // 2. A -> B (500ms) -> A records real dwell
            HandleForegroundEvent(b, 3000, 3000, false);
            HandleForegroundEvent(a, 3500, 3500, false);
            Check(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(b),
                  "real 500ms stay was not recorded");

            // 3. A -> B (50ms) -> C preserves rapid 3-window switch
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            HandleForegroundEvent(a, 4000, 4000, false);
            HandleForegroundEvent(b, 5000, 5000, false);
            HandleForegroundEvent(c, 5050, 5050, false);
            const char* whyB = AltTabIneligibilityReason(b);
            const char* whyC = AltTabIneligibilityReason(c);
            if (!(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(b))) {
                std::string diag = "rapid 3-window switch lost previous window: size=" + std::to_string(g_mru.size()) +
                                   " mru0=" + (g_mru.empty() ? "none" : FormatHexPtr(g_mru[0].hwnd)) +
                                   " repB=" + FormatHexPtr(RepresentativeOf(b)) +
                                   " whyB=" + (whyB ? whyB : "ok") +
                                   " whyC=" + (whyC ? whyC : "ok");
                throw std::runtime_error(diag);
            }

            // 4. Hidden/tool owned popups must not promote owner B
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            HandleForegroundEvent(a, 6000, 6000, false);
            HandleForegroundEvent(ownedHidden, 7000, 7000, false);
            HandleForegroundEvent(ownedTool, 7500, 7500, false);
            Check(g_observedForeground.hwnd == RepresentativeOf(a),
                  "hidden or tool owned popup promoted owner window");

            // 5. Negative tick skew (eventTime < CurrentTick) must not wrap unsigned dwellMs
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            HandleForegroundEvent(a, 10000, 10000, false);
            HandleForegroundEvent(b, 10010, 10010, false);
            HandleForegroundEvent(a, 10008, 10012, false);
            bool bWrapped = std::any_of(g_mru.begin(), g_mru.end(), [&](const ForegroundWindow& fw) {
                return fw.hwnd == RepresentativeOf(b);
            });
            Check(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(a) && !bWrapped,
                  "signed tick skew wrapped into ghost MRU entry");

            // 6. SyncForegroundMru must also respect ghost round-trip filter
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            uint32_t nowTick = CurrentTick();
            HandleForegroundEvent(a, nowTick - 1000, nowTick - 1000, false);
            HandleForegroundEvent(b, nowTick - 20, nowTick - 20, false);
            SyncForegroundMru(a);
            bool bSynced = std::any_of(g_mru.begin(), g_mru.end(), [&](const ForegroundWindow& fw) {
                return fw.hwnd == RepresentativeOf(b);
            });
            Check(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(a) && !bSynced,
                  "SyncForegroundMru bypassed ghost round-trip filter");

            // 7. verifyLiveForeground=true must not drop A -> B -> C when live foreground != A
            HWND liveFg = GetForegroundWindow();
            if (liveFg != a && NormalizeForeground(liveFg) != a) {
                g_mru.clear();
                g_observedForeground = ForegroundWindow{};
                HandleForegroundEvent(a, 8000, 8000, false, false);
                HandleForegroundEvent(b, 8500, 8500, false, true);
                Check(g_observedForeground.hwnd == RepresentativeOf(b),
                      "verifyLiveForeground dropped rapid A -> B -> C switch");
            }

            // 8. Duplicate foreground event after long dwell must not reset ghost dwell timer
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            HandleForegroundEvent(a, 1000, 1000, false);
            HandleForegroundEvent(b, 2000, 2000, false);
            HandleForegroundEvent(b, 7000, 7000, false);
            HandleForegroundEvent(a, 7100, 7100, false);
            bool bRetained = std::any_of(g_mru.begin(), g_mru.end(), [&](const ForegroundWindow& fw) {
                return fw.hwnd == RepresentativeOf(b);
            });
            Check(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(b) &&
                  g_observedForeground.hwnd == RepresentativeOf(a) && bRetained,
                  "duplicate foreground event reset ghost dwell timer");

            // 9. IsHiddenOrToolForeground filters raw hidden/tool popups while allowing normal windows
            Check(IsHiddenOrToolForeground(ownedHidden) && IsHiddenOrToolForeground(ownedTool),
                  "IsHiddenOrToolForeground failed to reject hidden/tool popup");
            Check(!IsHiddenOrToolForeground(a) && !IsHiddenOrToolForeground(b),
                  "IsHiddenOrToolForeground rejected normal visible window");
        } catch (...) {
            DestroyWindow(ownedTool); DestroyWindow(ownedHidden);
            DestroyWindow(c); DestroyWindow(b); DestroyWindow(a);
            g_mru = savedMru; g_observedForeground = savedObs; g_hasForegroundWatermark = savedWm;
            throw;
        }
        DestroyWindow(ownedTool); DestroyWindow(ownedHidden);
        DestroyWindow(c); DestroyWindow(b); DestroyWindow(a);
        g_mru = savedMru; g_observedForeground = savedObs; g_hasForegroundWatermark = savedWm;
    });

    RunTest("startup graphics warmup stays hidden and reuses the device on first render", [] {
        Check(g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr)), "CreateOverlayWindows failed");
        try {
            WarmStartupGraphics(11);
            Check(g_renderer.gfxInitialized && g_renderer.headerFormat && g_renderer.borderSurface &&
                  g_renderer.ringSurface, "graphics were not prepared");
            Check(!IsWindowVisible(g_renderer.panelHwnd) && !IsWindowVisible(g_renderer.chromeHwnd) &&
                  g_renderer.thumbs.empty() && g_renderer.cardSlotVisuals.empty() && !g_session,
                  "warmup exposed the overlay or created a session");
            auto* device = g_renderer.dcompDevice.Get();
            std::vector<AppEntry> apps(1);
            apps[0].title = L"First window";
            logic::OverlayLayout layout{};
            logic::ComputeLayout(RECT{0, 0, 1920, 1080}, 1, 1.0, layout);
            Check(g_renderer.RenderFullVisualTree(apps, layout, 0, 0, false, ArgbColor{255, 0, 120, 215}) &&
                  g_renderer.dcompDevice.Get() == device && !g_renderer.cardCache.empty(),
                  "first render did not reuse the warm device");
        } catch (...) {
            g_renderer.DestroyOverlayWindows();
            throw;
        }
        g_renderer.DestroyOverlayWindows();
    });

    RunTest("popup delay clamps bounds and deferred reveal skips overlay on quick tap", [] {
        Check(ClampPopupDelayMs(-5) == 0 && ClampPopupDelayMs(80) == 80 && ClampPopupDelayMs(5000) == kMaxPopupDelayMs,
              "popup delay clamp failed");
        g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr));
        g_app.apps.clear();
        g_app.apps.push_back(AppEntry{reinterpret_cast<HWND>(1), L"a.exe", L"First", g_icons.fallbackIcon, nullptr, 0, -1, false, "a|1"});
        g_app.apps.push_back(AppEntry{reinterpret_cast<HWND>(2), L"b.exe", L"Second", g_icons.fallbackIcon, nullptr, 1, -1, false, "b|2"});
        logic::ComputeLayout(RECT{0, 0, 1920, 1080}, 2, 1.0, g_app.layout);
        g_app.index = 1; g_app.pageStart = 0; g_session = true; g_app.overlayRevealed = false;
        EndSession();
        Check(!IsWindowVisible(g_renderer.panelHwnd) && !IsWindowVisible(g_renderer.chromeHwnd),
              "quick-tap EndSession left overlay visible");

        g_app.apps.push_back(AppEntry{reinterpret_cast<HWND>(1), L"a.exe", L"First", g_icons.fallbackIcon, nullptr, 0, -1, false, "a|1"});
        g_app.apps.push_back(AppEntry{reinterpret_cast<HWND>(2), L"b.exe", L"Second", g_icons.fallbackIcon, nullptr, 1, -1, false, "b|2"});
        g_app.index = 1; g_app.pageStart = 0; g_session = true; g_app.overlayRevealed = false;
        MoveIndex(1);
        Check(g_app.overlayRevealed && IsWindowVisible(g_renderer.panelHwnd) && IsWindowVisible(g_renderer.chromeHwnd),
              "MoveIndex before reveal did not show overlay");
        EndSession();
        g_renderer.DestroyOverlayWindows();
    });

    RunTest("pid exe cache hits and invalidates when process creation time changes", [] {
        DWORD pid = GetCurrentProcessId();
        g_pidExeCache.erase(pid);
        std::wstring realExe = ExePathOfPidCached(pid, false);
        Check(!realExe.empty() && g_pidExeCache.count(pid) == 1, "pid exe cache did not populate");
        g_pidExeCache[pid] = PidExeCacheEntry{1, L"C:\\stale\\fake.exe", 0};
        std::wstring refreshed = ExePathOfPidCached(pid, false);
        Check(EqualsOrdinalIgnoreCase(refreshed, realExe), "pid exe cache did not invalidate on creation time mismatch");
    });

    RunTest("DirectComposition retained visual tree reuses 10/11 card surfaces with zero rebuilds", [] {
        Check(g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr)), "CreateOverlayWindows failed");
        std::vector<AppEntry> list10, list11;
        HICON ico = LoadIconW(nullptr, IDI_APPLICATION);
        for (int i = 0; i < 11; i++) {
            AppEntry e{reinterpret_cast<HWND>(static_cast<uintptr_t>(i + 1)), L"app.exe",
                       L"App " + std::to_wstring(i), ico, nullptr, i, -1, false, "app|" + std::to_string(i)};
            if (i < 10) list10.push_back(e);
            list11.push_back(e);
        }
        RECT work{0, 0, 1920, 1080};
        logic::OverlayLayout L10{}, L11{};
        logic::ComputeLayout(work, 10, 1.0, L10);
        logic::ComputeLayout(work, 11, 1.0, L11);
        Check(g_renderer.RenderFullVisualTree(list10, L10, 0, 1, false, ArgbColor{255, 0, 120, 215}), "render 10 failed");
        Check(g_renderer.RenderFullVisualTree(list11, L11, 0, 1, false, ArgbColor{255, 0, 120, 215}), "render 11 failed");

        g_renderer.surfaceBuilds = 0;
        for (int r = 0; r < 6; r++) {
            if (r % 2 == 0) g_renderer.RenderFullVisualTree(list10, L10, 0, 1, false, ArgbColor{255, 0, 120, 215});
            else g_renderer.RenderFullVisualTree(list11, L11, 0, 1, false, ArgbColor{255, 0, 120, 215});
        }
        Check(g_renderer.surfaceBuilds == 0, "alternating 10/11 rebuilt card surfaces");

        HWND fgBefore = GetForegroundWindow();
        g_renderer.PreparePanel(L10, false, true);
        g_renderer.RevealOverlay(L10);
        PumpMessagesOnce();
        Check(IsWindowVisible(g_renderer.panelHwnd) && IsWindowVisible(g_renderer.chromeHwnd), "reveal failed");
        Check(GetForegroundWindow() == fgBefore, "reveal stole foreground");
        g_renderer.MoveFocusRing(L10, 0, 10, 3);
        g_renderer.HideOverlay(g_app.msgHwnd, nullptr, false);
        Check(!IsWindowVisible(g_renderer.panelHwnd) && !IsWindowVisible(g_renderer.chromeHwnd), "hide failed");
        g_renderer.DestroyOverlayWindows();
    });

    RunTest("async thumbnail unregister queue drains cleanly", [] {
        g_renderer.pendingUnregisterThumbs.push_back(nullptr);
        g_renderer.pendingUnregisterThumbs.push_back(reinterpret_cast<HTHUMBNAIL>(0x1234));
        g_renderer.DrainPendingUnregisterThumbs();
        Check(g_renderer.pendingUnregisterThumbs.empty(), "pending thumbnail queue did not drain");
    });

    RunTest("hook health timer interval backs off when idle and resets on pending work", [] {
        Check(DesiredHookHealthIntervalMs(true, 60000) == 250, "pending work did not select 250ms");
        Check(DesiredHookHealthIntervalMs(false, 500) == 2000, "active window did not select 2000ms");
        Check(DesiredHookHealthIntervalMs(false, 15000) == 15000, "medium idle did not select 15000ms");
        Check(DesiredHookHealthIntervalMs(false, 45000) == 30000, "deep idle did not select 30000ms");
    });

    RunTest("hook keys deferral gating", [] {
        int64_t since = 0;
        HookKeysGate g = EvaluateHookKeysGate(false, true, since, 1000);
        Check(g.defer && !g.logRecoveryProceeding && since == 1000, "initial keys down did not defer");
        g = EvaluateHookKeysGate(false, true, since, 3500);
        Check(!g.defer && !g.logRecoveryProceeding, "routine probe logged recovery proceeding");
        g = EvaluateHookKeysGate(false, false, since, 3600);
        Check(!g.defer && since == 0, "keys release did not reset timestamp");
        g = EvaluateHookKeysGate(true, true, since, 5000);
        Check(g.defer && !g.logRecoveryProceeding && since == 5000, "recovery keys down did not defer");
        g = EvaluateHookKeysGate(true, true, since, 7000);
        Check(!g.defer && g.logRecoveryProceeding && since == 7000, "recovery proceeding did not log");
    });

    RunTest("tray tooltip formats full version without truncation", [] {
        std::wstring tip = FormatTrayTooltip(kAppVersion);
        std::wstring expected = std::wstring(L"AppHopper ") + kAppVersion + L" - Alt+Tab across windows";
        Check(tip == expected, "tray tooltip text mismatch");
        wchar_t buf[128]{};
        std::wcsncpy(buf, tip.c_str(), 127);
        buf[127] = L'\0';
        Check(std::wstring(buf) == expected && std::wstring(buf).find(kAppVersion) != std::wstring::npos,
              "tray tooltip buffer truncated version");
    });

    RunTest("overlay reveal promotes demoted panel and chrome above topmost windows", [] {
        Check(g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr)), "CreateOverlayWindows failed");
        HWND competing = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                                         L"STATIC", L"", WS_POPUP | WS_VISIBLE,
                                         10, 10, 80, 80, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
        Check(competing != nullptr, "failed to create competing topmost window");
        SetWindowPos(g_renderer.panelHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        SetWindowPos(g_renderer.chromeHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        logic::OverlayLayout L{};
        logic::ComputeLayout(RECT{0, 0, 1920, 1080}, 4, 1.0, L);
        bool ok = g_renderer.RevealOverlay(L, competing);
        Check(ok, "RevealOverlay reported buried overlay");
        Check(IsWindowVisible(g_renderer.panelHwnd) && IsWindowVisible(g_renderer.chromeHwnd),
              "overlay windows not visible after reveal");
        Check((GetWindowLongW(g_renderer.panelHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0 &&
              (GetWindowLongW(g_renderer.chromeHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0,
              "overlay lost WS_EX_TOPMOST");
        Check(!OverlayRenderer::IsWindowBuriedBelow(g_renderer.chromeHwnd, g_renderer.panelHwnd),
              "chrome buried below panel");
        Check(!OverlayRenderer::IsWindowBuriedBelow(g_renderer.panelHwnd, competing),
              "panel buried below competing topmost window");
        DestroyWindow(competing);
        g_renderer.DestroyOverlayWindows();
    });

    RunTest("TaskbarCreated message filter and VDM RPC disconnect detection", [] {
        Check(g_app.taskbarCreatedMsg != 0, "TaskbarCreated message not registered");
        Check(ChangeWindowMessageFilterEx(g_app.msgHwnd, g_app.taskbarCreatedMsg, MSGFLT_ALLOW, nullptr) != FALSE,
              "ChangeWindowMessageFilterEx failed");
        Check(IsVdmRpcDisconnected(static_cast<HRESULT>(0x800706BAL)), "RPC_S_SERVER_UNAVAILABLE not detected");
        Check(IsVdmRpcDisconnected(static_cast<HRESULT>(0x80010108L)), "RPC_E_DISCONNECTED not detected");
        Check(!IsVdmRpcDisconnected(S_OK), "S_OK falsely flagged as RPC disconnect");
    });

    RunTest("dedicated TIME_CRITICAL hook thread isolates WH_KEYBOARD_LL from UI thread", [] {
        Check(StartHookThread(), "StartHookThread failed");
        Check(g_hooks.threadId != 0 && g_hooks.threadId != GetCurrentThreadId(),
              "hook thread was not isolated from UI thread");
        Check(GetThreadPriority(g_hooks.threadHandle) == THREAD_PRIORITY_TIME_CRITICAL,
              "hook thread priority is not TIME_CRITICAL");
        g_hooks.probeTag.store(static_cast<ULONG_PTR>(0x41504851u ^ GetCurrentProcessId()), std::memory_order_release);
        Check(InstallKeyboardHook("thread-isolation-test"), "InstallKeyboardHook failed");
        g_hooks.probeSeen.store(false, std::memory_order_release);
        Check(SendHookProbe(QpcToMs(QpcNow())), "SendHookProbe failed");
        int64_t deadline = QpcNow() + QpcFreq() * 2;
        while (!g_hooks.probeSeen.load(std::memory_order_acquire) && QpcNow() < deadline) {
            Sleep(5); // Intentionally do NOT pump UI thread messages
        }
        bool seen = g_hooks.probeSeen.load(std::memory_order_acquire);
        UninstallKeyboardHook();
        StopHookThread();
        Check(seen, "dedicated hook thread did not process input while UI thread was blocked");
    });

    RunTest("fast-path enumeration rejects toolwindows without table insertion", [] {
        HWND tw = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, L"STATIC", L"ToolWin",
                                  WS_POPUP | WS_VISIBLE, 10, 10, 80, 80, nullptr, nullptr,
                                  GetModuleHandleW(nullptr), nullptr);
        Check(tw != nullptr, "failed to create toolwindow");
        g_windowTable.erase(tw);
        const char* why = AltTabIneligibleIgnoreChain(tw);
        bool inserted = (g_windowTable.count(tw) != 0);
        DestroyWindow(tw);
        Check(why != nullptr && std::strcmp(why, "toolwindow") == 0, "toolwindow not rejected");
        Check(!inserted, "toolwindow was inserted into windowTable");
    });

    RunTest("hit-test snapshot isolates mouse coordinates and session sequence", [] {
        logic::OverlayLayout L{};
        logic::ComputeLayout(RECT{0, 0, 1920, 1080}, 4, 1.0, L);
        RECT panelRc{100, 100, 100 + L.panelW, 100 + L.panelH};
        UpdateHitTestSnapshot(panelRc, 0, L, 42);
        RECT t0 = logic::TileRect(L, 0);
        int cx = panelRc.left + (t0.left + t0.right) / 2;
        int cy = panelRc.top + (t0.top + t0.bottom) / 2;
        AcquireSRWLockShared(&g_hooks.hitLock);
        int slot = SlotAtPhysicalSnapshot(cx, cy, g_hooks.hitPanelRect, g_hooks.hitLayout);
        uint32_t seq = g_hooks.hitSessionSeq;
        ReleaseSRWLockShared(&g_hooks.hitLock);
        Check(slot == 0 && seq == 42, "hit-test snapshot mismatch");
    });

    RunTest("autostart task XML round-trips and validates executable and SID", [] {
        std::wstring sid = L"S-1-5-21-1000-2000-3000-1001";
        std::wstring exe = L"C:\\Portable\\AppHopper\\AppHopper.exe";
        std::wstring xml = BuildStartupTaskXml(exe, sid);
        Check(StartupTaskXmlMatches(xml, exe, sid), "generated startup XML did not match");
        Check(!StartupTaskXmlMatches(xml, L"C:\\Other\\AppHopper.exe", sid), "wrong exe matched");

        std::wstring uiExe = L"C:\\Program Files\\AppHopper\\AppHopper.exe";
        std::wstring uiXml = BuildStartupTaskXml(uiExe, sid, true);
        Check(StartupTaskXmlMatches(uiXml, uiExe, sid, true), "generated UIAccess startup XML did not match");
        Check(!StartupTaskXmlMatches(uiXml, L"C:\\Other\\AppHopper.exe", sid, true), "wrong UIAccess exe matched");
        Check(!StartupTaskXmlMatches(uiXml, uiExe, sid, false), "UIAccess XML matched non-UIAccess mode");
    });

    RunTest("zero GDI/USER/handle leak across 30 overlay open-move-hide cycles", [] {
        g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr));
        std::vector<AppEntry> list10;
        HICON ico = LoadIconW(nullptr, IDI_APPLICATION);
        for (int i = 0; i < 10; i++) {
            list10.push_back(AppEntry{reinterpret_cast<HWND>(static_cast<uintptr_t>(i + 1)), L"app.exe",
                                      L"LeakTest " + std::to_wstring(i), ico, nullptr, i, -1, false, "l|" + std::to_string(i)});
        }
        logic::OverlayLayout L{};
        logic::ComputeLayout(RECT{0, 0, 1920, 1080}, 10, 1.0, L);
        // Warmup 2 cycles
        for (int w = 0; w < 2; w++) {
            g_renderer.PreparePanel(L, false, true);
            g_renderer.RenderFullVisualTree(list10, L, 0, 1, false, ArgbColor{255, 0, 120, 215});
            g_renderer.RevealOverlay(L);
            g_renderer.MoveFocusRing(L, 0, 10, 2);
            g_renderer.HideOverlay(g_app.msgHwnd, nullptr, false);
        }
        DWORD gdi0 = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
        DWORD usr0 = GetGuiResources(GetCurrentProcess(), GR_USEROBJECTS);
        DWORD hnd0 = 0;
        GetProcessHandleCount(GetCurrentProcess(), &hnd0);
        for (int c = 0; c < 30; c++) {
            g_renderer.PreparePanel(L, false, true);
            g_renderer.RenderFullVisualTree(list10, L, 0, 1, false, ArgbColor{255, 0, 120, 215});
            g_renderer.RevealOverlay(L);
            g_renderer.MoveFocusRing(L, 0, 10, c % 10);
            g_renderer.HideOverlay(g_app.msgHwnd, nullptr, false);
        }
        DWORD gdi1 = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
        DWORD usr1 = GetGuiResources(GetCurrentProcess(), GR_USEROBJECTS);
        DWORD hnd1 = 0;
        GetProcessHandleCount(GetCurrentProcess(), &hnd1);
        g_renderer.DestroyOverlayWindows();
        Check(gdi1 <= gdi0 + 2 && usr1 <= usr0 + 2 && hnd1 <= hnd0 + 4, "resource leak detected across 30 cycles");
    });

    RunTest("alt menu mask state machine and DefWindowProc SC_KEYMENU suppression", [] {
        Check(MapVirtualKeyW(kMenuMaskVk, MAPVK_VK_TO_CHAR) == 0, "menu mask vk produced a character");

        static int maskEmitCount = 0;
        static bool maskEmitSucceeds = true;
        maskEmitCount = 0;
        maskEmitSucceeds = true;
        auto fakeSendMask = []() -> bool {
            if (!maskEmitSucceeds) return false;
            maskEmitCount++;
            return true;
        };

        bool masked = false;
        Check(!UpdateAltMenuMaskOnKey(masked, VK_TAB, false, true), "Tab misclassified as Alt");
        EnsureAltMenuMasked(masked, fakeSendMask);
        Check(masked && maskEmitCount == 1, "first captured Alt+Tab did not emit mask");
        Check(!UpdateAltMenuMaskOnKey(masked, VK_TAB, true, true), "Tab up misclassified as Alt");
        Check(!UpdateAltMenuMaskOnKey(masked, VK_TAB, false, true), "second Tab misclassified as Alt");
        EnsureAltMenuMasked(masked, fakeSendMask);
        Check(masked && maskEmitCount == 1, "repeated Tab while Alt held re-emitted mask");
        Check(UpdateAltMenuMaskOnKey(masked, VK_LMENU, true, false), "LMENU up not detected");
        Check(!masked, "Alt up did not clear menu mask state");
        EnsureAltMenuMasked(masked, fakeSendMask);
        Check(masked && maskEmitCount == 2, "next Alt+Tab session did not emit mask");
        Check(!UpdateAltMenuMaskOnKey(masked, VK_SHIFT, false, false) && !masked,
              "missing Alt up did not self-heal when altFlag became false");
        maskEmitSucceeds = false;
        EnsureAltMenuMasked(masked, fakeSendMask);
        Check(!masked && maskEmitCount == 2, "failed mask emission latched masked=true");

        static int keyMenuCount = 0;
        keyMenuCount = 0;
        struct MaskProbe {
            static LRESULT CALLBACK WndProc(HWND hw, UINT msg, WPARAM wp, LPARAM lp) {
                if (msg == WM_SYSCOMMAND && (wp & 0xFFF0) == SC_KEYMENU) {
                    keyMenuCount++;
                    return 0;
                }
                return DefWindowProcW(hw, msg, wp, lp);
            }
        };
        static const wchar_t* kMaskProbeClass = L"AppHopperMenuMaskProbeWin";
        static bool probeClassRegistered = false;
        if (!probeClassRegistered) {
            WNDCLASSEXW wc{sizeof(wc)};
            wc.lpfnWndProc = &MaskProbe::WndProc;
            wc.hInstance = GetModuleHandleW(nullptr);
            wc.lpszClassName = kMaskProbeClass;
            RegisterClassExW(&wc);
            probeClassRegistered = true;
        }
        HWND probeWin = CreateWindowExW(0, kMaskProbeClass, L"MaskProbe", WS_OVERLAPPEDWINDOW,
                                        40, 40, 200, 120, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
        Check(probeWin != nullptr, "failed to create menu mask probe window");
        const LPARAM altDownLp = static_cast<LPARAM>((0x38UL << 16) | (1UL << 29) | 1UL);
        const LPARAM altUpLp = static_cast<LPARAM>((0x38UL << 16) | (1UL << 30) | (1UL << 31) | 1UL);
        const LPARAM maskDownLp = static_cast<LPARAM>((1UL << 29) | 1UL);
        const LPARAM maskUpLp = static_cast<LPARAM>((1UL << 29) | (1UL << 30) | (1UL << 31) | 1UL);
        try {
            SendMessageW(probeWin, WM_SYSKEYDOWN, VK_MENU, altDownLp);
            SendMessageW(probeWin, WM_SYSKEYUP, VK_MENU, altUpLp);
            Check(keyMenuCount == 1, "bare Alt did not trigger DefWindowProc SC_KEYMENU baseline");

            keyMenuCount = 0;
            SendMessageW(probeWin, WM_SYSKEYDOWN, VK_MENU, altDownLp);
            SendMessageW(probeWin, WM_SYSKEYDOWN, kMenuMaskVk, maskDownLp);
            SendMessageW(probeWin, WM_SYSKEYUP, kMenuMaskVk, maskUpLp);
            SendMessageW(probeWin, WM_SYSKEYUP, VK_MENU, altUpLp);
            Check(keyMenuCount == 0, "masked Alt still triggered DefWindowProc SC_KEYMENU");

            keyMenuCount = 0;
            SendMessageW(probeWin, WM_SYSKEYDOWN, VK_MENU, altDownLp);
            SendMessageW(probeWin, WM_SYSKEYUP, VK_MENU, altUpLp);
            Check(keyMenuCount == 1, "bare Alt after masked sequence did not preserve menu behavior");
        } catch (...) {
            DestroyWindow(probeWin);
            throw;
        }
        DestroyWindow(probeWin);
    });

    RunTest("AttachThreadInput bypass guard catches explorer.exe and leaves normal windows eligible", [] {
        Check(IsExplorerExePath(L"C:\\Windows\\explorer.exe"), "lowercase explorer.exe not detected");
        Check(IsExplorerExePath(L"C:\\Windows\\EXPLORER.EXE"), "uppercase EXPLORER.EXE not detected");
        Check(!IsExplorerExePath(L"C:\\Tools\\not_explorer.exe"), "non-explorer exe misclassified");
        Check(!IsExplorerExePath(L""), "empty path misclassified as explorer.exe");

        HWND desktop = GetDesktopWindow();
        Check(IsExplorerProcessWindow(desktop), "desktop window not recognized as explorer/shell");
        const char* desktopReason = ThreadAttachBypassReason(desktop);
        Check(desktopReason != nullptr && std::strcmp(desktopReason, "explorer.exe") == 0,
              "desktop window did not return explorer.exe bypass reason");

        if (HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr)) {
            Check(IsExplorerProcessWindow(tray), "Shell_TrayWnd not recognized as explorer/shell");
            const char* trayReason = ThreadAttachBypassReason(tray);
            Check(trayReason != nullptr && std::strcmp(trayReason, "explorer.exe") == 0,
                  "Shell_TrayWnd did not return explorer.exe bypass reason");
        }

        HWND normal = CreateTestWindow(40, 40, 120, 80, nullptr, false);
        Check(normal != nullptr, "failed to create normal test window");
        bool isExp = IsExplorerProcessWindow(normal);
        const char* normalReason = ThreadAttachBypassReason(normal);
        DestroyWindow(normal);
        Check(!isExp && normalReason == nullptr, "normal test window wrongly bypassed AttachThreadInput");
    });

    RunTest("repo invariants: MRU observers route through EligibleForeground", [] {
        std::string mruSrc = ReadRepoTextFile(L"src\\mru.hpp");
        if (mruSrc.empty()) return; // skipped if run outside repo root
        std::string err = CheckMruSourceInvariants(mruSrc);
        Check(err.empty(), err.c_str());

        std::string badReconcile = mruSrc;
        size_t pos = badReconcile.find("EligibleForeground eligible = ResolveEligibleForeground(raw, true);");
        Check(pos != std::string::npos, "expected ResolveEligibleForeground in ReconcileForeground");
        badReconcile.replace(pos, 67, "HWND rep = NormalizeForeground(raw);");
        Check(!CheckMruSourceInvariants(badReconcile).empty(),
              "CheckMruSourceInvariants failed to reject raw NormalizeForeground bypass in ReconcileForeground");
    });

    RunTest("repo invariants: overlay Z-order owned by PromoteOverlayTopmost", [] {
        const wchar_t* files[] = {
            L"src\\app.hpp", L"src\\renderer.hpp", L"src\\activation.hpp",
            L"src\\hooks.hpp", L"src\\mru.hpp", L"src\\window_table.hpp"
        };
        for (const wchar_t* rel : files) {
            std::string content = ReadRepoTextFile(rel);
            if (content.empty()) return; // skipped if run outside repo root
            std::string name(rel, rel + wcslen(rel));
            std::string err = CheckZOrderSourceInvariants(name, content);
            Check(err.empty(), err.c_str());
        }
        std::string badDefer = "hdwp = DeferWindowPos(hdwp, chromeHwnd, HWND_TOP, 0, 0, 10, 10, SWP_SHOWWINDOW);\n";
        Check(!CheckZOrderSourceInvariants("src\\renderer.hpp", badDefer).empty(),
              "CheckZOrderSourceInvariants failed to reject DeferWindowPos with HWND_TOP");
        std::string badExternal = "SetWindowPos(g_renderer.panelHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE);\n";
        Check(!CheckZOrderSourceInvariants("src\\app.hpp", badExternal).empty(),
              "CheckZOrderSourceInvariants failed to reject external overlay SetWindowPos");
    });

    RunTest("repo invariants: install-uiaccess.ps1 matches autostart UIAccess XML", [] {
        std::string ps1Src = ReadRepoTextFile(L"install-uiaccess.ps1");
        std::string manifestSrc = ReadRepoTextFile(L"app.uiaccess.manifest");
        if (ps1Src.empty() || manifestSrc.empty()) return; // skipped if run outside repo root
        std::string err = CheckUIAccessInstallContract(ps1Src, manifestSrc);
        Check(err.empty(), err.c_str());

        std::string badDirect = "<Task><Actions><Exec><Command>$InstalledExe</Command></Exec></Actions></Task>";
        Check(!CheckUIAccessInstallContract(badDirect, manifestSrc).empty(),
              "CheckUIAccessInstallContract failed to reject direct <Command>$InstalledExe</Command>");
        std::string badWmi = "Invoke-CimMethod -ClassName Win32_Process -MethodName Create\n<Task></Task>";
        Check(!CheckUIAccessInstallContract(badWmi, manifestSrc).empty(),
              "CheckUIAccessInstallContract failed to reject Win32_Process.Create");
    });

    RunTest("repo invariants: window visibility events bridge to MRU without cache bypass", [] {
        std::string wtSrc = ReadRepoTextFile(L"src\\window_table.hpp");
        if (wtSrc.empty()) return; // skipped if run outside repo root
        std::string err = CheckWindowTableMruBridgeInvariants(wtSrc);
        Check(err.empty(), err.c_str());

        std::string badEarlyReturn = wtSrc;
        size_t pos = badEarlyReturn.find("if (it != g_windowTable.end()) {");
        Check(pos != std::string::npos, "expected g_windowTable lookup guard in OnWindowEvent");
        badEarlyReturn.replace(pos, 32, "if (it == g_windowTable.end()) return;\n    {");
        Check(!CheckWindowTableMruBridgeInvariants(badEarlyReturn).empty(),
              "CheckWindowTableMruBridgeInvariants failed to reject early-return cache bypass");

        std::string badDesktopCache = wtSrc;
        size_t dPos = badDesktopCache.find("tw->onCurrentDesktop || hwnd != GetForegroundWindow()");
        Check(dPos != std::string::npos, "expected foreground guard on onCurrentDesktop cache");
        badDesktopCache.replace(dPos, 53, "true");
        Check(!CheckWindowTableMruBridgeInvariants(badDesktopCache).empty(),
              "CheckWindowTableMruBridgeInvariants failed to reject unguarded negative desktop cache");
    });

    RunTest("MRU promotes newly opened hidden-then-shown and tool-then-normal windows to index 1", [] {
        auto savedMru = g_mru;
        auto savedObs = g_observedForeground;
        auto savedPending = g_pendingForeground;
        auto savedWm = g_hasForegroundWatermark;
        auto savedTimerFn = g_foregroundRecheckTimerControl;

        auto makeWin = [&](int x, int y, bool show, DWORD exStyle) {
            HWND h = CreateTestWindow(x, y, 220, 140, nullptr, show, true);
            if (exStyle != WS_EX_APPWINDOW) {
                LONG cur = GetWindowLongW(h, GWL_EXSTYLE);
                SetWindowLongW(h, GWL_EXSTYLE, (cur & ~WS_EX_APPWINDOW) | static_cast<LONG>(exStyle));
            }
            return h;
        };

        HWND old0 = makeWin(20, 20, true, WS_EX_APPWINDOW);
        HWND old1 = makeWin(40, 40, true, WS_EX_APPWINDOW);
        HWND old2 = makeWin(60, 60, true, WS_EX_APPWINDOW);
        HWND old3 = makeWin(80, 80, true, WS_EX_APPWINDOW);
        HWND wechat = makeWin(100, 100, true, WS_EX_APPWINDOW);
        HWND article = makeWin(120, 120, false, WS_EX_APPWINDOW); // hidden at activation time
        HWND toolToNormal = makeWin(140, 140, true, WS_EX_TOOLWINDOW);
        HWND ownedTool = CreateTestWindow(160, 160, 140, 90, wechat, true, false);
        SetWindowLongW(ownedTool, GWL_EXSTYLE, GetWindowLongW(ownedTool, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
        HWND edge = makeWin(180, 180, true, WS_EX_APPWINDOW);

        for (int i = 0; i < 25; i++) {
            PumpMessagesOnce();
            if (OnCurrentDesktop(old0) && OnCurrentDesktop(wechat) && OnCurrentDesktop(edge)) break;
            Sleep(10);
        }

        auto cleanup = [&]() {
            for (HWND h : {ownedTool, toolToNormal, article, edge, wechat, old3, old2, old1, old0}) {
                DestroyWindow(h);
            }
            g_mru = savedMru;
            g_observedForeground = savedObs;
            g_pendingForeground = savedPending;
            g_hasForegroundWatermark = savedWm;
            g_foregroundRecheckTimerControl = savedTimerFn;
        };

        try {
            // Scenario A: WeChatAppEx hidden-then-shown before any second EVENT_SYSTEM_FOREGROUND
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_pendingForeground = PendingForeground{};
            g_hasForegroundWatermark = false;
            g_foregroundRecheckTimerControl = nullptr;

            HandleForegroundEvent(old0, 1000, 1000, false, false);
            HandleForegroundEvent(old1, 2000, 2000, false, false);
            HandleForegroundEvent(old2, 3000, 3000, false, false);
            HandleForegroundEvent(old3, 4000, 4000, false, false);
            HandleForegroundEvent(wechat, 5000, 5000, false, false);

            HandleForegroundEvent(article, 10000, 10000, false, false);
            Check(g_pendingForeground.hwnd == article, "hidden activation did not arm pending foreground");
            ShowWindow(article, SW_SHOWNOACTIVATE);
            for (int i = 0; i < 25; i++) {
                PumpMessagesOnce();
                if (OnCurrentDesktop(article)) break;
                Sleep(10);
            }
            Check(HandleForegroundVisibilityTransition(article, article, 10040, false),
                  "visibility transition failed to observe newly shown article window");
            Check(g_pendingForeground.hwnd == nullptr, "pending foreground was not cleared after observation");

            HandleForegroundEvent(edge, 13000, 13000, false, false);
            std::vector<AppEntry> entries;
            std::vector<HWND> list = {edge, wechat, old3, old2, old1, old0, article};
            for (size_t i = 0; i < list.size(); i++) {
                AppEntry e;
                e.reprHwnd = RepresentativeOf(list[i]);
                e.rank = static_cast<int>(i);
                e.mru = -1;
                entries.push_back(std::move(e));
            }
            RankForegroundHistory(entries);
            SortSessionEntries(RepresentativeOf(edge), entries, true);
            Check(entries.size() >= 2 && entries[1].reprHwnd == RepresentativeOf(article),
                  "hidden-then-shown article window did not land at switcher index 1");

            // Scenario B: transient WS_EX_TOOLWINDOW cleared without SHOW event -> recheck timer observes it
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_pendingForeground = PendingForeground{};
            HandleForegroundEvent(wechat, 20000, 20000, false, false);
            HandleForegroundEvent(toolToNormal, 21000, 21000, false, false);
            Check(g_pendingForeground.hwnd == toolToNormal, "toolwindow activation did not arm pending foreground");
            LONG tEx = GetWindowLongW(toolToNormal, GWL_EXSTYLE);
            SetWindowLongW(toolToNormal, GWL_EXSTYLE, (tEx & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW);
            Check(HandleForegroundRecheck(toolToNormal, 21100, false),
                  "recheck timer failed to observe window after clearing WS_EX_TOOLWINDOW");
            HandleForegroundEvent(edge, 24000, 24000, false, false);
            Check(!g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(toolToNormal),
                  "tool-then-normal window was not promoted to MRU top");

            // Scenario C: persistent toolwindow exhausts bounded retries and clears pending state
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_pendingForeground = PendingForeground{};
            HandleForegroundEvent(wechat, 30000, 30000, false, false);
            HandleForegroundEvent(ownedTool, 31000, 31000, false, false);
            Check(g_pendingForeground.hwnd == ownedTool, "ownedTool did not arm pending foreground");
            for (int r = 0; r <= kForegroundRecheckMaxRetries + 2; r++) {
                HandleForegroundRecheck(ownedTool, 31100 + r * 150, false);
            }
            Check(g_pendingForeground.hwnd == nullptr, "persistent tool popup did not exhaust retries cleanly");
            Check(g_observedForeground.hwnd == RepresentativeOf(wechat),
                  "persistent tool popup polluted observed foreground");

            // Scenario D: background ShowWindow must not steal MRU from current live foreground
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_pendingForeground = PendingForeground{};
            HandleForegroundEvent(wechat, 40000, 40000, false, false);
            HandleForegroundEvent(edge, 41000, 41000, false, false);
            Check(!HandleForegroundVisibilityTransition(article, edge, 41500, false),
                  "background ShowWindow unexpectedly changed MRU");
            Check(g_observedForeground.hwnd == RepresentativeOf(edge),
                  "background ShowWindow altered observed foreground");

            // Scenario E: sub-250ms hidden->shown->return flash still ignored as ghost round-trip
            HWND flash = makeWin(200, 200, false, WS_EX_APPWINDOW);
            g_mru.clear();
            g_observedForeground = ForegroundWindow{};
            g_pendingForeground = PendingForeground{};
            HandleForegroundEvent(old0, 50000, 50000, false, false);
            HandleForegroundEvent(wechat, 51000, 51000, false, false);
            HandleForegroundEvent(flash, 52000, 52000, false, false);
            ShowWindow(flash, SW_SHOWNOACTIVATE);
            for (int i = 0; i < 25; i++) {
                PumpMessagesOnce();
                if (OnCurrentDesktop(flash)) break;
                Sleep(10);
            }
            Check(HandleForegroundVisibilityTransition(flash, flash, 52030, false),
                  "flash window was not observed on visibility transition");
            HandleForegroundEvent(wechat, 52120, 52120, false, false);
            bool flashInMru = std::any_of(g_mru.begin(), g_mru.end(), [&](const ForegroundWindow& fw) {
                return fw.hwnd == RepresentativeOf(flash);
            });
            DestroyWindow(flash);
            Check(!flashInMru && !g_mru.empty() && g_mru[0].hwnd == RepresentativeOf(wechat),
                  "sub-250ms hidden->shown->return flash bypassed ghost round-trip filter");
        } catch (...) {
            cleanup();
            throw;
        }
        cleanup();
    });

    RunTest("pending Tab keeps direction and timestamp including tick wrap", [] {
        for (DWORD tick : {0ul, 1ul, 0xfffffffful}) {
            for (bool reverse : {false, true}) {
                auto tab = PackTab(tick, reverse);
                Check(tab && (tab >> 2) == tick && bool(tab & 1) == reverse, "Tab timestamp lost");
            }
        }
        Check(UiCpuUs() >= 0, "thread CPU time unavailable");
    });

    RunTest("hard fault snapshot returns a monotonic process counter", [] {
        auto first = ProcessHardFaults();
        Check(first >= 0 && ProcessHardFaults() >= first, "hard fault snapshot unavailable");
    });

    // Micro-benchmarks
    ReportBench("bench_fault_snapshot", 20, [&](int) { ProcessHardFaults(); });
    InstallWindowEventHooks();
    for (int w = 0; w < 5; w++) EnumerateEntries(nullptr, {});
    ReportBench("bench_enum", 50, [&](int) { EnumerateEntries(nullptr, {}); },
                "table=" + std::to_string(g_windowTable.size()) + " pidCache=" + std::to_string(g_pidExeCache.size()));
    UninstallWindowEventHooks();

    {
        g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr));
        std::vector<AppEntry> list10, list11;
        HICON ico = LoadIconW(nullptr, IDI_APPLICATION);
        for (int i = 0; i < 11; i++) {
            AppEntry e{reinterpret_cast<HWND>(static_cast<uintptr_t>(i + 1)), L"bench.exe",
                       L"Bench Window " + std::to_wstring(i), ico, nullptr, i, -1, false, "b|" + std::to_string(i)};
            if (i < 10) list10.push_back(e);
            list11.push_back(e);
        }
        RECT work{0, 0, 1920, 1080};
        logic::OverlayLayout L10{}, L11{};
        logic::ComputeLayout(work, 10, 1.0, L10);
        logic::ComputeLayout(work, 11, 1.0, L11);
        g_renderer.RenderFullVisualTree(list10, L10, 0, 1, false, ArgbColor{255, 0, 120, 215});
        g_renderer.RenderFullVisualTree(list11, L11, 0, 1, false, ArgbColor{255, 0, 120, 215});

        g_renderer.surfaceBuilds = 0;
        ReportBench("bench_chrome_alternating", 40, [&](int i) {
            if (i % 2 == 0) g_renderer.RenderFullVisualTree(list10, L10, 0, 1, false, ArgbColor{255, 0, 120, 215});
            else g_renderer.RenderFullVisualTree(list11, L11, 0, 1, false, ArgbColor{255, 0, 120, 215});
        }, "surfaceBuilds=" + std::to_string(g_renderer.surfaceBuilds));

        ReportBench("bench_move_index", 60, [&](int i) {
            g_renderer.MoveFocusRing(L11, 0, 11, i % 11);
        });
        // Pair both policies with one changed title. Exclude Trim itself from redraw time.
        std::vector<int64_t> redraw[2];
        for (int i = 0; i < 80; ++i) {
            int trim = (i ^ (i >> 1)) & 1;
            list11[0].title = L"Changed " + std::to_wstring(i);
            if (trim) g_renderer.TrimGraphics();
            int64_t begin = QpcNow();
            OverlayRenderer::RenderStats stats{};
            bool ok = g_renderer.RenderFullVisualTree(list11, L11, 0, 1, false, ArgbColor{255, 0, 120, 215}, &stats);
            redraw[trim].push_back(QpcToUs(QpcNow() - begin));
            if (!ok || stats.builds != 1) {
                ++g_testFailures;
                std::printf("FAIL expected one changed card per redraw\n");
                break;
            }
        }
        for (int trim : {0, 1}) {
            auto& v = redraw[trim];
            if (v.size() != 40) continue;
            std::sort(v.begin(), v.end());
            std::printf("bench_redraw trim=%d n=40 p50Us=%lld p95Us=%lld maxUs=%lld\n",
                        trim, (long long)v[19], (long long)v[37], (long long)v.back());
        }
        g_renderer.DestroyOverlayWindows();
    }

    {
        HWND fgOrig = GetForegroundWindow();
        HWND f1 = CreateTestWindow(40, 40, 200, 100, nullptr, true, true);
        HWND f2 = CreateTestWindow(80, 80, 200, 100, nullptr, true, true);
        PumpMessagesOnce();
        int okCount = 0;
        ReportBench("bench_commit_handoff", 20, [&](int i) {
            HWND target = (i % 2 == 0) ? f1 : f2;
            if (ForceForeground(target)) okCount++;
        });
        std::printf("bench_commit_handoff ok=%d/20\n", okCount);
        DestroyWindow(f2);
        DestroyWindow(f1);
        if (fgOrig && IsWindow(fgOrig)) SetForegroundWindow(fgOrig);
    }

    std::printf("failures=%d\n", g_testFailures);
    return g_testFailures == 0 ? 0 : 1;
}

inline int RunHookHealthTests() {
    setvbuf(stdout, nullptr, _IONBF, 0);
    g_hooks.probeTag.store(static_cast<ULONG_PTR>(0x41504850u ^ GetCurrentProcessId()), std::memory_order_release);
    if (!InstallKeyboardHook("self-test")) {
        std::printf("FAIL hook-health-test: InstallKeyboardHook failed\n");
        return 1;
    }
    int64_t now = QpcToMs(QpcNow());
    g_hooks.nextProbeAt = 0;
    HookHealthTick(now);
    int64_t deadline = QpcNow() + QpcFreq() * 2;
    while (!g_hooks.probeSeen.load(std::memory_order_acquire) && QpcNow() < deadline) {
        PumpMessagesOnce();
        Sleep(10);
    }
    bool seen = g_hooks.probeSeen.load(std::memory_order_acquire);
    UninstallKeyboardHook();
    StopHookThread();
    std::printf("%s hook-health-test probeSeen=%s\n",
                seen ? "PASS" : "FAIL", seen ? "true" : "false");
    return seen ? 0 : 1;
}

inline int RunStartupBench(int64_t entryQpc) {
    setvbuf(stdout, nullptr, _IONBF, 0);
    g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr));
    g_icons.Init(g_app.msgHwnd);
    InstallKeyboardHook("startup-bench");
    InstallForegroundHook();
    InstallWindowEventHooks();
    int64_t readyQpc = QpcNow();
    PROCESS_MEMORY_COUNTERS_EX pmc{sizeof(pmc)};
    GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pmc), sizeof(pmc));
    std::printf("startup_ms=%.2f working_set_mb=%.2f private_mb=%.2f\n",
                QpcToUs(readyQpc - entryQpc) / 1000.0,
                pmc.WorkingSetSize / 1000000.0,
                pmc.PrivateUsage / 1000000.0);
    UninstallWindowEventHooks();
    UninstallForegroundHook();
    UninstallKeyboardHook();
    StopHookThread();
    g_icons.Shutdown();
    g_renderer.DestroyOverlayWindows();
    return 0;
}

inline int RunIdleBench(int seconds) {
    setvbuf(stdout, nullptr, _IONBF, 0);
    if (seconds < 1) seconds = 1;
    g_hooks.probeTag.store(static_cast<ULONG_PTR>(0x41504850u ^ GetCurrentProcessId()), std::memory_order_release);
    g_renderer.CreateOverlayWindows(GetModuleHandleW(nullptr));
    g_icons.Init(g_app.msgHwnd);
    InstallKeyboardHook("idle-bench");
    InstallForegroundHook();
    InstallWindowEventHooks();
    SetTimer(g_app.msgHwnd, kTimerHookHealth, 2000, nullptr);
    static constexpr UINT_PTR kTimerIdleStop = 99;
    SetTimer(g_app.msgHwnd, kTimerIdleStop, static_cast<UINT>(seconds * 1000), nullptr);

    auto procCpuMs = []() -> double {
        FILETIME c{}, e{}, k{}, u{};
        if (!GetProcessTimes(GetCurrentProcess(), &c, &e, &k, &u)) return 0.0;
        uint64_t kt = (static_cast<uint64_t>(k.dwHighDateTime) << 32) | k.dwLowDateTime;
        uint64_t ut = (static_cast<uint64_t>(u.dwHighDateTime) << 32) | u.dwLowDateTime;
        return static_cast<double>(kt + ut) / 10000.0;
    };

    double cpu0 = procCpuMs();
    DWORD gdi0 = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
    DWORD usr0 = GetGuiResources(GetCurrentProcess(), GR_USEROBJECTS);
    DWORD hnd0 = 0;
    GetProcessHandleCount(GetCurrentProcess(), &hnd0);

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        if (msg.message == WM_TIMER && msg.wParam == kTimerIdleStop) {
            KillTimer(g_app.msgHwnd, kTimerIdleStop);
            break;
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    double cpu1 = procCpuMs();
    DWORD gdi1 = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
    DWORD usr1 = GetGuiResources(GetCurrentProcess(), GR_USEROBJECTS);
    DWORD hnd1 = 0;
    GetProcessHandleCount(GetCurrentProcess(), &hnd1);
    PROCESS_MEMORY_COUNTERS_EX pmc{sizeof(pmc)};
    GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pmc), sizeof(pmc));

    std::printf("idle_s=%d cpu_ms=%.2f ws_mb=%.2f priv_mb=%.2f gdi_delta=%ld user_delta=%ld handle_delta=%ld\n",
                seconds, cpu1 - cpu0, pmc.WorkingSetSize / 1000000.0, pmc.PrivateUsage / 1000000.0,
                static_cast<long>(gdi1) - static_cast<long>(gdi0),
                static_cast<long>(usr1) - static_cast<long>(usr0),
                static_cast<long>(hnd1) - static_cast<long>(hnd0));

    KillTimer(g_app.msgHwnd, kTimerHookHealth);
    UninstallWindowEventHooks();
    UninstallForegroundHook();
    UninstallKeyboardHook();
    StopHookThread();
    g_icons.Shutdown();
    g_renderer.DestroyOverlayWindows();
    return 0;
}

} // namespace apphopper
