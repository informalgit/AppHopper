#pragma once

#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#ifndef NTDDI_VERSION
#define NTDDI_VERSION 0x0A000000
#endif
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <windows.h>
#include <objbase.h>
#include <shellapi.h>
#include <shlobj.h>
#include <dwmapi.h>
#include <shellscalingapi.h>
#include <wtsapi32.h>
#include <shobjidl.h>
#include <appmodel.h>
#include <bcrypt.h>
#include <sddl.h>
#include <aclapi.h>
#include <winhttp.h>
#include <wincodec.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <dcomp.h>
#include <d2d1_1.h>
#include <dwrite_1.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <deque>
#include <memory>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace apphopper {

inline constexpr const wchar_t* kAppVersion = L"1.5.1";
inline std::wstring FormatTrayTooltip(const wchar_t* version) {
    return std::wstring(L"AppHopper ") + (version ? version : L"") + L" - Alt+Tab across windows";
}
inline constexpr const wchar_t* kSettingsKey = L"Software\\AppHopper";
inline constexpr int kDefaultPopupDelayMs = 0;
inline constexpr int kMaxPopupDelayMs = 1000;
inline constexpr ULONG_PTR kReplayInputTag = 0x41504852u;
inline constexpr WORD kMenuMaskVk = 0xE8; // Unassigned VK used to mask bare-Alt SC_KEYMENU

inline constexpr UINT WM_APP_START = WM_APP + 1;
inline constexpr UINT WM_APP_NEXT = WM_APP + 2;
inline constexpr UINT WM_APP_PREV = WM_APP + 3;
inline constexpr UINT WM_APP_COMMIT = WM_APP + 4;
inline constexpr UINT WM_APP_CANCEL = WM_APP + 5;
inline constexpr UINT WM_APP_COMMITAT = WM_APP + 6;
inline constexpr UINT WM_APP_EXIT = WM_APP + 7;
inline constexpr UINT WM_APP_UNREGISTER_THUMBS = WM_APP + 8;
inline constexpr UINT WM_APP_MOVE_ROW = WM_APP + 9;
inline constexpr UINT WM_APP_LAST = WM_APP_MOVE_ROW;
inline constexpr UINT WM_APP_TRAY = WM_APP + 20;
inline constexpr UINT WM_APP_ICON_READY = WM_APP + 21;
inline constexpr UINT WM_APP_DEFERRED_DONE = WM_APP + 22;
inline constexpr UINT WM_APP_UPDATE_CHECK_DONE = WM_APP + 23;
inline constexpr UINT WM_APP_UPDATE_PREPARE_DONE = WM_APP + 24;

inline constexpr UINT_PTR kTimerSessionWatchdog = 1;
inline constexpr UINT_PTR kTimerHookHealth = 2;
inline constexpr UINT_PTR kTimerLiveRefresh = 3;
inline constexpr UINT_PTR kTimerRevealDelay = 4;
inline constexpr UINT_PTR kTimerIconRefresh = 5;
inline constexpr UINT_PTR kTimerUpdateSignal = 6;
inline constexpr UINT_PTR kTimerWarmup = 7;
inline constexpr UINT_PTR kTimerFirstPump = 8;
inline constexpr UINT_PTR kTimerTrayRetry = 9;
inline constexpr UINT_PTR kTimerForegroundRecheck = 10;

inline constexpr UINT kTrayIconId = 1;
inline constexpr UINT kMenuToggle = 1001;
inline constexpr UINT kMenuStartup = 1002;
inline constexpr UINT kMenuUpdate = 1003;
inline constexpr UINT kMenuExit = 1004;

inline constexpr size_t kMaxHealthLogBytes = 256 * 1024;
inline constexpr size_t kMaxVerboseLogBytes = 8 * 1024 * 1024;

template <typename T>
class ComPtr {
public:
    ComPtr() noexcept = default;
    ComPtr(std::nullptr_t) noexcept {}
    ~ComPtr() { Reset(); }
    ComPtr(const ComPtr&) = delete;
    ComPtr& operator=(const ComPtr&) = delete;
    ComPtr(ComPtr&& o) noexcept : ptr_(o.ptr_) { o.ptr_ = nullptr; }
    ComPtr& operator=(ComPtr&& o) noexcept {
        if (this != &o) {
            Reset();
            ptr_ = o.ptr_;
            o.ptr_ = nullptr;
        }
        return *this;
    }

    T* Get() const noexcept { return ptr_; }
    T** Put() noexcept {
        Reset();
        return &ptr_;
    }
    void** PutVoid() noexcept {
        Reset();
        return reinterpret_cast<void**>(&ptr_);
    }
    T* operator->() const noexcept { return ptr_; }
    explicit operator bool() const noexcept { return ptr_ != nullptr; }

    void Reset(T* p = nullptr) noexcept {
        if (ptr_) ptr_->Release();
        ptr_ = p;
    }
    T* Detach() noexcept {
        T* p = ptr_;
        ptr_ = nullptr;
        return p;
    }

private:
    T* ptr_ = nullptr;
};

struct HandleGuard {
    HANDLE h = nullptr;
    HandleGuard() = default;
    explicit HandleGuard(HANDLE v) : h(v) {}
    ~HandleGuard() { Reset(); }
    HandleGuard(const HandleGuard&) = delete;
    HandleGuard& operator=(const HandleGuard&) = delete;
    bool Valid() const { return h != nullptr && h != INVALID_HANDLE_VALUE; }
    void Reset(HANDLE v = nullptr) {
        if (Valid()) CloseHandle(h);
        h = v;
    }
};

struct RegKeyGuard {
    HKEY h = nullptr;
    ~RegKeyGuard() { if (h) RegCloseKey(h); }
    HKEY* Put() { if (h) { RegCloseKey(h); h = nullptr; } return &h; }
};

inline int64_t QpcFreq() {
    static int64_t freq = [] {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return f.QuadPart > 0 ? f.QuadPart : 10000000LL;
    }();
    return freq;
}

inline int64_t QpcNow() {
    LARGE_INTEGER c{};
    QueryPerformanceCounter(&c);
    return c.QuadPart;
}

inline int64_t QpcToUs(int64_t delta) {
    return (delta * 1000000LL) / QpcFreq();
}

inline int64_t QpcToMs(int64_t delta) {
    return (delta * 1000LL) / QpcFreq();
}

inline uint32_t CurrentTick() {
    return GetTickCount();
}

inline std::string WideToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (len <= 0) return {};
    std::string out(static_cast<size_t>(len), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), len, nullptr, nullptr);
    return out;
}

inline std::wstring Utf8ToWide(const std::string& s) {
    if (s.empty()) return {};
    int len = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    if (len <= 0) return {};
    std::wstring out(static_cast<size_t>(len), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), len);
    return out;
}

inline bool EqualsOrdinalIgnoreCase(const std::wstring& a, const std::wstring& b) {
    return a.size() == b.size() && CompareStringOrdinal(a.c_str(), static_cast<int>(a.size()), b.c_str(), static_cast<int>(b.size()), TRUE) == CSTR_EQUAL;
}

inline bool EndsWithOrdinalIgnoreCase(const std::wstring& s, const std::wstring& suffix) {
    if (s.size() < suffix.size()) return false;
    return CompareStringOrdinal(s.c_str() + (s.size() - suffix.size()), static_cast<int>(suffix.size()),
                                suffix.c_str(), static_cast<int>(suffix.size()), TRUE) == CSTR_EQUAL;
}

inline std::wstring FileNameOf(const std::wstring& path) {
    size_t pos = path.find_last_of(L"\\/");
    return pos == std::wstring::npos ? path : path.substr(pos + 1);
}

inline std::wstring FileNameWithoutExt(const std::wstring& path) {
    std::wstring name = FileNameOf(path);
    size_t dot = name.find_last_of(L'.');
    return dot == std::wstring::npos ? name : name.substr(0, dot);
}

inline std::wstring DirectoryOf(const std::wstring& path) {
    size_t pos = path.find_last_of(L"\\/");
    return pos == std::wstring::npos ? std::wstring{} : path.substr(0, pos);
}

inline std::wstring ExecutablePath() {
    std::wstring buf(1024, L'\0');
    DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
    while (len == buf.size()) {
        buf.resize(buf.size() * 2);
        len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
    }
    buf.resize(len);
    return buf;
}

inline std::wstring FullPathOf(const std::wstring& path) {
    if (path.empty()) return {};
    DWORD len = GetFullPathNameW(path.c_str(), 0, nullptr, nullptr);
    if (len == 0) return path;
    std::wstring out(len, L'\0');
    DWORD n = GetFullPathNameW(path.c_str(), len, out.data(), nullptr);
    if (n == 0 || n >= len) return path;
    out.resize(n);
    return out;
}

inline std::string FormatHexPtr(HWND hwnd) {
    char buf[32];
    std::snprintf(buf, sizeof(buf), "0x%llX", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(hwnd)));
    return buf;
}

inline int ClampPopupDelayMs(int ms) {
    if (ms < 0) return 0;
    if (ms > kMaxPopupDelayMs) return kMaxPopupDelayMs;
    return ms;
}

inline bool LoadEnabled() {
    RegKeyGuard k;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kSettingsKey, 0, KEY_READ, k.Put()) != ERROR_SUCCESS) return true;
    DWORD val = 1, type = 0, cb = sizeof(val);
    if (RegQueryValueExW(k.h, L"Enabled", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &cb) != ERROR_SUCCESS || type != REG_DWORD)
        return true;
    return val != 0;
}

inline void SaveEnabled(bool enabled) {
    RegKeyGuard k;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, kSettingsKey, 0, nullptr, 0, KEY_WRITE, nullptr, k.Put(), nullptr) == ERROR_SUCCESS) {
        DWORD v = enabled ? 1u : 0u;
        RegSetValueExW(k.h, L"Enabled", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&v), sizeof(v));
    }
}

inline int LoadPopupDelayMs() {
    RegKeyGuard k;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kSettingsKey, 0, KEY_READ, k.Put()) != ERROR_SUCCESS) return kDefaultPopupDelayMs;
    DWORD val = kDefaultPopupDelayMs, type = 0, cb = sizeof(val);
    if (RegQueryValueExW(k.h, L"PopupDelayMs", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &cb) != ERROR_SUCCESS || type != REG_DWORD)
        return kDefaultPopupDelayMs;
    return ClampPopupDelayMs(static_cast<int>(val));
}

inline void SavePopupDelayMs(int ms) {
    RegKeyGuard k;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, kSettingsKey, 0, nullptr, 0, KEY_WRITE, nullptr, k.Put(), nullptr) == ERROR_SUCCESS) {
        DWORD v = static_cast<DWORD>(ClampPopupDelayMs(ms));
        RegSetValueExW(k.h, L"PopupDelayMs", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&v), sizeof(v));
    }
}

// ================= Theme & Accent =================
struct ArgbColor {
    uint8_t a = 255, r = 0, g = 0, b = 0;
    bool operator==(const ArgbColor& o) const noexcept { return a == o.a && r == o.r && g == o.g && b == o.b; }
    bool operator!=(const ArgbColor& o) const noexcept { return !(*this == o); }
    COLORREF ToColorRef() const noexcept { return RGB(r, g, b); }
    uint32_t ToUint32() const noexcept {
        return (static_cast<uint32_t>(a) << 24) | (static_cast<uint32_t>(r) << 16) |
               (static_cast<uint32_t>(g) << 8) | static_cast<uint32_t>(b);
    }
};

struct ThemeState {
    bool cached = false;
    bool light = false;
    ArgbColor accent{255, 0, 120, 215};

    void Invalidate() { cached = false; }
    void Ensure() {
        if (cached) return;
        light = false;
        {
            RegKeyGuard k;
            if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize", 0, KEY_READ, k.Put()) == ERROR_SUCCESS) {
                DWORD val = 0, type = 0, cb = sizeof(val);
                if (RegQueryValueExW(k.h, L"AppsUseLightTheme", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &cb) == ERROR_SUCCESS && type == REG_DWORD)
                    light = val != 0;
            }
        }
        accent = ArgbColor{255, 0, 120, 215};
        {
            RegKeyGuard k;
            if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\DWM", 0, KEY_READ, k.Put()) == ERROR_SUCCESS) {
                DWORD val = 0, type = 0, cb = sizeof(val);
                if (RegQueryValueExW(k.h, L"AccentColor", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &cb) == ERROR_SUCCESS && type == REG_DWORD) {
                    accent = ArgbColor{255, static_cast<uint8_t>(val & 0xFF),
                                       static_cast<uint8_t>((val >> 8) & 0xFF),
                                       static_cast<uint8_t>((val >> 16) & 0xFF)};
                }
            }
        }
        cached = true;
    }
    bool LightTheme() { Ensure(); return light; }
    ArgbColor AccentColor() { Ensure(); return accent; }
};

inline ThemeState g_theme;

inline ArgbColor CardColor(bool light) { return light ? ArgbColor{179, 255, 255, 255} : ArgbColor{210, 18, 18, 18}; }
inline ArgbColor CardSolid(bool light) { return light ? ArgbColor{255, 248, 248, 248} : ArgbColor{255, 20, 20, 20}; }
inline ArgbColor CardStrokeC(bool light) { return light ? ArgbColor{15, 0, 0, 0} : ArgbColor{25, 0, 0, 0}; }
inline ArgbColor PanelStrokeC(bool light) { return light ? ArgbColor{24, 0, 0, 0} : ArgbColor{64, 255, 255, 255}; }
inline ArgbColor PanelFillC(bool light) { return light ? ArgbColor{255, 243, 243, 243} : ArgbColor{255, 84, 84, 84}; }
inline ArgbColor HeaderTextC(bool light) { return light ? ArgbColor{255, 26, 26, 26} : ArgbColor{255, 235, 235, 235}; }
inline ArgbColor FocusShadowC(bool light) { return light ? ArgbColor{120, 255, 255, 255} : ArgbColor{150, 0, 0, 0}; }

// ================= Logging =================
inline bool UnsafeLogDirectory(const std::wstring& dir) {
    DWORD attr = GetFileAttributesW(dir.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
}

inline bool UnsafeLogFile(const std::wstring& path) {
    DWORD attr = GetFileAttributesW(path.c_str());
    if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return true;
    HandleGuard h(CreateFileW(path.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                              nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!h.Valid()) return false;
    BY_HANDLE_FILE_INFORMATION info{};
    if (GetFileInformationByHandle(h.h, &info) && info.nNumberOfLinks > 1) return true;
    return false;
}

struct Logger {
    bool verbose = false;
    std::wstring healthPath;
    std::wstring healthDirReady;
    CRITICAL_SECTION healthCs{};
    CONDITION_VARIABLE healthCv{};
    std::deque<std::string> healthQueue;
    bool healthInit = false;
    bool healthDraining = false;
    bool healthStop = false;
    HANDLE healthThread = nullptr;

    HANDLE logFile = INVALID_HANDLE_VALUE;
    size_t logBytes = 0;
    DWORD pid = GetCurrentProcessId();

    void InitHealth(const std::wstring& path) {
        if (!healthInit) {
            InitializeCriticalSection(&healthCs);
            InitializeConditionVariable(&healthCv);
            healthInit = true;
        }
        healthPath = path;
        healthStop = false;
        if (!healthThread) {
            healthThread = CreateThread(nullptr, 0, &Logger::HealthThreadProc, this, 0, nullptr);
        }
    }

    void OpenVerboseLog() {
        std::wstring logPath = DirectoryOf(ExecutablePath()) + L"\\apphopper.log";
        if (UnsafeLogFile(logPath)) return;
        logFile = CreateFileW(logPath.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        logBytes = 0;
    }

    void CloseVerboseLog() {
        if (logFile != INVALID_HANDLE_VALUE) {
            CloseHandle(logFile);
            logFile = INVALID_HANDLE_VALUE;
        }
    }

    void ShutdownHealth(DWORD timeoutMs = 500) {
        if (!healthInit) return;
        EnterCriticalSection(&healthCs);
        healthStop = true;
        WakeAllConditionVariable(&healthCv);
        LeaveCriticalSection(&healthCs);
        if (healthThread) {
            WaitForSingleObject(healthThread, timeoutMs);
            CloseHandle(healthThread);
            healthThread = nullptr;
        }
        DeleteCriticalSection(&healthCs);
        healthInit = false;
    }

    std::string LogText(const std::wstring& text) const {
        if (!verbose) return "<redacted>";
        std::string utf8 = WideToUtf8(text);
        std::string out;
        out.reserve(utf8.size());
        for (char ch : utf8) {
            if (ch == '\r') out += "\\r";
            else if (ch == '\n') out += "\\n";
            else out += ch;
        }
        return out;
    }

    void Log(const std::string& msg) {
        if (logFile == INVALID_HANDLE_VALUE) return;
        SYSTEMTIME st{};
        GetLocalTime(&st);
        char prefix[32];
        std::snprintf(prefix, sizeof(prefix), "%02u:%02u:%02u.%03u ",
                      st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
        std::string line = std::string(prefix) + msg + "\r\n";
        if (logBytes + line.size() > kMaxVerboseLogBytes) return;
        DWORD written = 0;
        if (!WriteFile(logFile, line.data(), static_cast<DWORD>(line.size()), &written, nullptr) || written != line.size()) {
            CloseVerboseLog();
            return;
        }
        logBytes += written;
    }

    void HealthLog(const std::string& msg) {
        if (!healthInit || healthPath.empty()) return;
        SYSTEMTIME st{};
        GetLocalTime(&st);
        char prefix[64];
        std::snprintf(prefix, sizeof(prefix), "%04u-%02u-%02u %02u:%02u:%02u.%03u pid=%lu ",
                      st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
                      static_cast<unsigned long>(pid));
        std::string line = std::string(prefix) + msg + "\r\n";
        EnterCriticalSection(&healthCs);
        if (!healthStop) {
            if (healthQueue.size() >= 256) healthQueue.pop_front();
            healthQueue.push_back(std::move(line));
            healthDraining = true;
            WakeConditionVariable(&healthCv);
        }
        LeaveCriticalSection(&healthCs);
    }

private:
    static DWORD WINAPI HealthThreadProc(LPVOID param) {
        auto* self = static_cast<Logger*>(param);
        for (;;) {
            std::string line;
            EnterCriticalSection(&self->healthCs);
            while (self->healthQueue.empty() && !self->healthStop) {
                self->healthDraining = false;
                SleepConditionVariableCS(&self->healthCv, &self->healthCs, INFINITE);
            }
            if (self->healthQueue.empty() && self->healthStop) {
                self->healthDraining = false;
                LeaveCriticalSection(&self->healthCs);
                return 0;
            }
            line = std::move(self->healthQueue.front());
            self->healthQueue.pop_front();
            LeaveCriticalSection(&self->healthCs);
            self->WriteHealthLine(line);
        }
    }

    void WriteHealthLine(const std::string& line) {
        std::wstring dir = DirectoryOf(healthPath);
        if (!dir.empty() && !EqualsOrdinalIgnoreCase(healthDirReady, dir)) {
            DWORD attr = GetFileAttributesW(dir.c_str());
            if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return;
            CreateDirectoryW(dir.c_str(), nullptr);
            if (UnsafeLogDirectory(dir)) return;
            healthDirReady = dir;
        }
        if (!dir.empty() && UnsafeLogDirectory(dir)) return;
        if (UnsafeLogFile(healthPath)) return;

        WIN32_FILE_ATTRIBUTE_DATA fad{};
        if (GetFileAttributesExW(healthPath.c_str(), GetFileExInfoStandard, &fad)) {
            uint64_t sz = (static_cast<uint64_t>(fad.nFileSizeHigh) << 32) | fad.nFileSizeLow;
            if (sz >= kMaxHealthLogBytes) {
                std::wstring p1 = healthPath + L".1";
                std::wstring p2 = healthPath + L".2";
                DeleteFileW(p2.c_str());
                MoveFileExW(p1.c_str(), p2.c_str(), MOVEFILE_REPLACE_EXISTING);
                MoveFileExW(healthPath.c_str(), p1.c_str(), MOVEFILE_REPLACE_EXISTING);
            }
        }
        HandleGuard h(CreateFileW(healthPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                  nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
        if (h.Valid()) {
            DWORD written = 0;
            WriteFile(h.h, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
        }
    }
};

inline Logger g_log;

inline std::wstring LocalHealthLogPath() {
    wchar_t* localAppData = nullptr;
    std::wstring path;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &localAppData)) && localAppData) {
        path = std::wstring(localAppData) + L"\\AppHopper\\apphopper-health.log";
        CoTaskMemFree(localAppData);
    }
    return path;
}

inline bool QueryProcessUIAccess() {
    HandleGuard token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.h)) return false;
    DWORD uiAccess = 0, len = 0;
    if (!GetTokenInformation(token.h, TokenUIAccess, &uiAccess, sizeof(uiAccess), &len)) return false;
    return uiAccess != 0;
}

inline DWORD QueryWindowBand(HWND hwnd) {
    if (!hwnd) return 0;
    HMODULE u32 = GetModuleHandleW(L"user32.dll");
    if (!u32) return 0;
    using PFN_GetWindowBand = BOOL(WINAPI*)(HWND, PDWORD);
    auto fn = reinterpret_cast<PFN_GetWindowBand>(GetProcAddress(u32, "GetWindowBand"));
    if (!fn) return 0;
    DWORD band = 0;
    return fn(hwnd, &band) ? band : 0;
}

} // namespace apphopper
