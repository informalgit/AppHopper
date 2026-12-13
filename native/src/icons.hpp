#pragma once

#include "common.hpp"
#include <cmath>

namespace apphopper {

inline constexpr size_t kMaxIconCacheEntries = 512;

struct IconReadyResult {
    std::wstring exe;
    HICON hIcon = nullptr;
};

struct IconCache {
    std::unordered_map<std::wstring, HICON> cache;
    std::deque<std::wstring> order;
    std::unordered_set<std::wstring> pending;
    std::deque<std::pair<std::wstring, HWND>> queue;
    CRITICAL_SECTION cs{};
    CONDITION_VARIABLE cv{};
    HANDLE worker = nullptr;
    HWND msgHwnd = nullptr;
    bool initialized = false;
    bool stopping = false;
    int queuedCount = 0;
    HICON fallbackIcon = nullptr;

    void Init(HWND hwnd) {
        msgHwnd = hwnd;
        if (!fallbackIcon) fallbackIcon = LoadIconW(nullptr, IDI_APPLICATION);
        if (!initialized) {
            InitializeCriticalSection(&cs);
            InitializeConditionVariable(&cv);
            initialized = true;
        }
        stopping = false;
        if (!worker) {
            worker = CreateThread(nullptr, 0, &IconCache::WorkerProc, this, 0, nullptr);
        }
    }

    void Shutdown() {
        if (!initialized) return;
        EnterCriticalSection(&cs);
        stopping = true;
        WakeAllConditionVariable(&cv);
        LeaveCriticalSection(&cs);
        if (worker) {
            WaitForSingleObject(worker, 500);
            CloseHandle(worker);
            worker = nullptr;
        }
        DeleteCriticalSection(&cs);
        initialized = false;
        for (auto& kv : cache) {
            if (kv.second && kv.second != fallbackIcon) DestroyIcon(kv.second);
        }
        cache.clear();
        order.clear();
        pending.clear();
        queue.clear();
    }

    HICON CachedIcon(const std::wstring& exe, HWND hwnd) {
        std::wstring key = exe.empty() ? L"?" : exe;
        auto it = cache.find(key);
        if (it != cache.end() && it->second != nullptr) return it->second;
        QueueIcon(key, hwnd);
        return fallbackIcon ? fallbackIcon : LoadIconW(nullptr, IDI_APPLICATION);
    }

    void QueueIcon(const std::wstring& exe, HWND hwnd) {
        if (!initialized) return;
        if (!pending.insert(exe).second) return;
        queuedCount++;
        EnterCriticalSection(&cs);
        queue.emplace_back(exe, hwnd);
        WakeConditionVariable(&cv);
        LeaveCriticalSection(&cs);
    }

    void Trim(const std::vector<std::wstring>& activeExes) {
        if (cache.size() < kMaxIconCacheEntries) return;
        std::unordered_set<std::wstring> inUse(activeExes.begin(), activeExes.end());
        size_t attempts = order.size();
        while (cache.size() >= kMaxIconCacheEntries && attempts-- > 0 && !order.empty()) {
            std::wstring oldest = std::move(order.front());
            order.pop_front();
            auto it = cache.find(oldest);
            if (it == cache.end()) continue;
            if (inUse.count(oldest)) {
                order.push_back(std::move(oldest));
                continue;
            }
            HICON h = it->second;
            cache.erase(it);
            if (h && h != fallbackIcon) DestroyIcon(h);
        }
    }

    static HICON CopyIconSafe(HICON h) {
        if (!h) return nullptr;
        return CopyIcon(h);
    }

    static HICON FetchAppIcon(HWND hwnd, const std::wstring& exe, HICON fallback) {
        DWORD_PTR res = 0;
        if (SendMessageTimeoutW(hwnd, WM_GETICON, ICON_SMALL2, 0, SMTO_ABORTIFHUNG, 100, &res) && res != 0) {
            if (HICON c = CopyIconSafe(reinterpret_cast<HICON>(res))) return c;
        }
        if (SendMessageTimeoutW(hwnd, WM_GETICON, ICON_BIG, 0, SMTO_ABORTIFHUNG, 100, &res) && res != 0) {
            if (HICON c = CopyIconSafe(reinterpret_cast<HICON>(res))) return c;
        }
        if (HICON c = CopyIconSafe(reinterpret_cast<HICON>(GetClassLongPtrW(hwnd, GCLP_HICONSM)))) return c;
        if (HICON c = CopyIconSafe(reinterpret_cast<HICON>(GetClassLongPtrW(hwnd, GCLP_HICON)))) return c;

        SHFILEINFOW sfi{};
        if (SHGetFileInfoW(exe.c_str(), FILE_ATTRIBUTE_NORMAL, &sfi, sizeof(sfi),
                           SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES) && sfi.hIcon) {
            return sfi.hIcon;
        }
        return CopyIconSafe(fallback);
    }

private:
    static DWORD WINAPI WorkerProc(LPVOID param) {
        auto* self = static_cast<IconCache*>(param);
        for (;;) {
            std::pair<std::wstring, HWND> req;
            EnterCriticalSection(&self->cs);
            while (self->queue.empty() && !self->stopping) {
                SleepConditionVariableCS(&self->cv, &self->cs, INFINITE);
            }
            if (self->stopping) {
                LeaveCriticalSection(&self->cs);
                return 0;
            }
            req = std::move(self->queue.front());
            self->queue.pop_front();
            LeaveCriticalSection(&self->cs);

            HICON icon = FetchAppIcon(req.second, req.first, self->fallbackIcon);
            auto* res = new IconReadyResult{std::move(req.first), icon};
            if (!self->msgHwnd || !PostMessageW(self->msgHwnd, WM_APP_ICON_READY, 0, reinterpret_cast<LPARAM>(res))) {
                if (res->hIcon && res->hIcon != self->fallbackIcon) DestroyIcon(res->hIcon);
                delete res;
            }
        }
    }
};

inline IconCache g_icons;

// Brand tray icon: overlapping Fluent blue window tiles + white header pill
inline HICON MakeTrayIcon() {
    int size = 16;
    HDC screenDc = GetDC(nullptr);
    if (screenDc) {
        int dpi = GetDeviceCaps(screenDc, LOGPIXELSX);
        size = std::max(16, static_cast<int>(std::lround(dpi * 16.0 / 96.0)));
        ReleaseDC(nullptr, screenDc);
    }
    if ((size & 1) == 1) size++;

    BITMAPV5HEADER bi{};
    bi.bV5Size = sizeof(bi);
    bi.bV5Width = size;
    bi.bV5Height = -size;
    bi.bV5Planes = 1;
    bi.bV5BitCount = 32;
    bi.bV5Compression = BI_BITFIELDS;
    bi.bV5RedMask = 0x00FF0000;
    bi.bV5GreenMask = 0x0000FF00;
    bi.bV5BlueMask = 0x000000FF;
    bi.bV5AlphaMask = 0xFF000000;

    void* bits = nullptr;
    HDC hdc = GetDC(nullptr);
    HBITMAP colorBmp = CreateDIBSection(hdc, reinterpret_cast<BITMAPINFO*>(&bi), DIB_RGB_COLORS, &bits, nullptr, 0);
    if (hdc) ReleaseDC(nullptr, hdc);
    if (!colorBmp || !bits) return LoadIconW(nullptr, IDI_APPLICATION);

    auto* px = static_cast<uint32_t*>(bits);
    std::memset(px, 0, static_cast<size_t>(size) * size * 4);

    auto inRoundRect = [](float x, float y, float rx, float ry, float rw, float rh, float r) -> bool {
        if (x < rx || x >= rx + rw || y < ry || y >= ry + rh) return false;
        float dx = 0.0f, dy = 0.0f;
        if (x < rx + r) dx = (rx + r) - x;
        else if (x > rx + rw - r) dx = x - (rx + rw - r);
        if (y < ry + r) dy = (ry + r) - y;
        else if (y > ry + rh - r) dy = y - (ry + rh - r);
        return (dx * dx + dy * dy) <= r * r;
    };

    auto blendPx = [&](int ix, int iy, uint8_t r, uint8_t g, uint8_t b, uint8_t a) {
        if (ix < 0 || iy < 0 || ix >= size || iy >= size || a == 0) return;
        uint32_t dst = px[iy * size + ix];
        uint8_t da = static_cast<uint8_t>((dst >> 24) & 0xFF);
        uint8_t dr = static_cast<uint8_t>((dst >> 16) & 0xFF);
        uint8_t dg = static_cast<uint8_t>((dst >> 8) & 0xFF);
        uint8_t db = static_cast<uint8_t>(dst & 0xFF);
        float sa = a / 255.0f;
        float inv = 1.0f - sa;
        uint8_t oa = static_cast<uint8_t>(std::min(255.0f, a + da * inv));
        uint8_t or_ = static_cast<uint8_t>(std::min(255.0f, r * sa + dr * inv));
        uint8_t og = static_cast<uint8_t>(std::min(255.0f, g * sa + dg * inv));
        uint8_t ob = static_cast<uint8_t>(std::min(255.0f, b * sa + db * inv));
        px[iy * size + ix] = (static_cast<uint32_t>(oa) << 24) | (static_cast<uint32_t>(or_) << 16) |
                             (static_cast<uint32_t>(og) << 8) | ob;
    };

    float cr = std::max(1.6f, size * 0.13f);
    float bx = size * 0.28f, by = size * 0.06f, bw = size * 0.66f, bh = size * 0.54f;
    float fx = size * 0.06f, fy = size * 0.38f, fw = size * 0.66f, fh = size * 0.56f;
    float sh = std::max(1.0f, size * 0.06f);
    float pillW = fw * 0.42f, pillH = std::max(1.8f, fh * 0.18f);
    float pillX = fx + (fw - pillW) * 0.5f, pillY = fy + std::max(1.8f, fh * 0.18f);

    for (int y = 0; y < size; y++) {
        for (int x = 0; x < size; x++) {
            float cx = x + 0.5f, cy = y + 0.5f;
            if (inRoundRect(cx, cy, bx, by, bw, bh, cr)) {
                float t = std::clamp(((cx - bx) / bw + (cy - by) / bh) * 0.5f, 0.0f, 1.0f);
                uint8_t r = static_cast<uint8_t>(0x40 + (0x00 - 0x40) * t);
                uint8_t g = static_cast<uint8_t>(0xC4 + (0x91 - 0xC4) * t);
                uint8_t b = static_cast<uint8_t>(0xFF + (0xEA - 0xFF) * t);
                blendPx(x, y, r, g, b, 255);
            }
            if (inRoundRect(cx, cy, fx + sh, fy - sh, fw, fh, cr)) {
                blendPx(x, y, 0x05, 0x19, 0x2D, 76);
            }
            if (inRoundRect(cx, cy, fx, fy, fw, fh, cr)) {
                float t = std::clamp(((cx - fx) / fw + (cy - fy) / fh) * 0.5f, 0.0f, 1.0f);
                uint8_t r = static_cast<uint8_t>(0x00 + (0x0A - 0x00) * t);
                uint8_t g = static_cast<uint8_t>(0x78 + (0x4D - 0x78) * t);
                uint8_t b = static_cast<uint8_t>(0xD4 + (0x8C - 0xD4) * t);
                blendPx(x, y, r, g, b, 255);
            }
            if (inRoundRect(cx, cy, pillX, pillY, pillW, pillH, pillH * 0.5f)) {
                blendPx(x, y, 255, 255, 255, 240);
            }
        }
    }

    HBITMAP maskBmp = CreateBitmap(size, size, 1, 1, nullptr);
    ICONINFO ii{};
    ii.fIcon = TRUE;
    ii.hbmColor = colorBmp;
    ii.hbmMask = maskBmp;
    HICON hIcon = CreateIconIndirect(&ii);
    DeleteObject(colorBmp);
    if (maskBmp) DeleteObject(maskBmp);
    return hIcon ? hIcon : LoadIconW(nullptr, IDI_APPLICATION);
}

} // namespace apphopper
