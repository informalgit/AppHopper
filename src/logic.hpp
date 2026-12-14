#pragma once

#include "common.hpp"
#include <climits>

namespace apphopper {

struct AppEntry {
    HWND reprHwnd = nullptr;
    std::wstring exe;
    std::wstring title;
    HICON icon = nullptr; // owned by IconCache; never destroyed by session
    HTHUMBNAIL thumb = nullptr;
    int rank = 0;
    int mru = -1;
    bool topmost = false;
    std::string key;
    bool ownEntry = false;
};

namespace logic {

inline constexpr int kMaxColumns = 6;
inline constexpr int kTopmostSortOffset = 0x40000000;

struct OverlayLayout {
    double scale = 1.0;
    int pad = 0, gap = 0, tileW = 0, tileH = 0, headerH = 0, previewH = 0, inner = 0, radius = 0, iconSize = 0;
    int cols = 0, rows = 0, pageSize = 0;
    int panelX = 0, panelY = 0, panelW = 0, panelH = 0;
    std::vector<int> rowCount;
    std::vector<int> rowX;
};

inline int Scaled(double scale, int v) {
    return static_cast<int>(v * scale + 0.5);
}

inline bool SingleTileFits(double scale, int workW, int workH) {
    int pad = Scaled(scale, 32);
    int width = 2 * pad + Scaled(scale, 270);
    int height = 2 * pad + Scaled(scale, 48) + 2 * Scaled(scale, 6) + Scaled(scale, 142);
    return width <= workW && height <= workH;
}

inline RECT TileRect(const OverlayLayout& L, int index) {
    int row = 0, col = 0;
    if (!L.rowCount.empty() && L.rows > 0) {
        row = L.rows - 1;
        col = index;
        for (int r = 0; r < L.rows; r++) {
            if (col < L.rowCount[r]) { row = r; break; }
            col -= L.rowCount[r];
        }
    } else {
        int c = L.cols > 0 ? L.cols : 1;
        row = index / c;
        col = index % c;
    }
    int left = (row < static_cast<int>(L.rowX.size()) ? L.rowX[row] : L.pad) + col * (L.tileW + L.gap);
    int top = L.pad + row * (L.tileH + L.gap);
    return RECT{left, top, left + L.tileW, top + L.tileH};
}

inline RECT PreviewRect(const OverlayLayout& L, RECT tile) {
    int stroke = Scaled(L.scale, 1);
    return RECT{tile.left + stroke, tile.top + L.headerH, tile.right - stroke, tile.bottom - stroke};
}

inline RECT HeaderRect(const OverlayLayout& L, RECT tile) {
    int margin = Scaled(L.scale, 12);
    return RECT{tile.left + margin, tile.top, tile.right - margin, tile.top + L.headerH};
}

inline RECT CoverSource(RECT dest, RECT avail) {
    int aw = avail.right - avail.left, ah = avail.bottom - avail.top;
    int dw = dest.right - dest.left, dh = dest.bottom - dest.top;
    if (aw <= 0 || ah <= 0 || dw <= 0 || dh <= 0) return avail;
    double destA = static_cast<double>(dw) / dh;
    double srcA = static_cast<double>(aw) / ah;
    if (srcA > destA) {
        int cw = static_cast<int>(ah * destA + 0.5);
        if (cw < 1) cw = 1;
        int x = avail.left + (aw - cw) / 2;
        return RECT{x, avail.top, x + cw, avail.bottom};
    }
    int ch = static_cast<int>(aw / destA + 0.5);
    if (ch < 1) ch = 1;
    int y = avail.top + (ah - ch) / 2;
    return RECT{avail.left, y, avail.right, y + ch};
}

inline void ComputeLayout(RECT work, int windowCount, double scale, OverlayLayout& L) {
    int workW = work.right - work.left, workH = work.bottom - work.top;
    if (workW > 0 && workH > 0 && scale > 0 && !SingleTileFits(scale, workW, workH)) {
        double low = 0.0, high = scale;
        for (int i = 0; i < 48; i++) {
            double candidate = (low + high) / 2.0;
            if (SingleTileFits(candidate, workW, workH)) low = candidate;
            else high = candidate;
        }
        scale = low;
    }
    L.scale = scale;
    L.pad = Scaled(scale, 32);
    L.gap = Scaled(scale, 26);
    L.tileW = Scaled(scale, 270);
    L.headerH = Scaled(scale, 48);
    L.previewH = Scaled(scale, 142);
    L.inner = Scaled(scale, 6);
    L.radius = Scaled(scale, 10);
    L.iconSize = Scaled(scale, 16);
    L.tileH = L.headerH + L.inner + L.previewH + L.inner;

    int count = windowCount < 0 ? 0 : windowCount;
    int colsFromWork = (workW - 2 * L.pad + L.gap) / (L.tileW + L.gap);
    if (colsFromWork < 1) colsFromWork = 1;
    int colsMax = std::min(kMaxColumns, colsFromWork);
    if (colsMax < 1) colsMax = 1;

    int rowsFromWork = (workH - 2 * L.pad + L.gap) / (L.tileH + L.gap);
    if (rowsFromWork < 1) rowsFromWork = 1;

    int totalRows = (count + colsMax - 1) / colsMax;
    if (totalRows < 1) totalRows = 1;
    L.rows = std::min(totalRows, rowsFromWork);
    if (L.rows < 1) L.rows = 1;
    L.pageSize = std::min(count, L.rows * colsMax);
    if (L.pageSize < 0) L.pageSize = 0;
    L.cols = std::min(colsMax, L.pageSize);

    L.rowCount.resize(static_cast<size_t>(L.rows));
    L.rowX.resize(static_cast<size_t>(L.rows));
    for (int r = 0; r < L.rows; r++) {
        int left = L.pageSize - r * colsMax;
        L.rowCount[r] = left >= colsMax ? colsMax : (left > 0 ? left : 0);
        L.rowX[r] = L.pad + (L.cols - L.rowCount[r]) * (L.tileW + L.gap) / 2;
    }

    L.panelW = 2 * L.pad + L.cols * L.tileW + std::max(0, L.cols - 1) * L.gap;
    L.panelH = 2 * L.pad + L.rows * L.tileH + std::max(0, L.rows - 1) * L.gap;
    L.panelX = work.left + (workW - L.panelW) / 2;
    L.panelY = work.top + (workH - L.panelH) / 2;
    if (L.panelX < work.left) L.panelX = work.left;
    if (L.panelY < work.top) L.panelY = work.top;
}

inline int PageStartFor(int selected, int windowCount, int pageSize) {
    if (windowCount <= 0 || pageSize <= 0) return 0;
    int idx = std::max(0, std::min(selected, windowCount - 1));
    return (idx / pageSize) * pageSize;
}

inline int InitialIndex(int count, bool reverse, bool fgPinned) {
    if (count <= 1) return 0;
    return reverse ? count - 1 : (fgPinned ? 1 : 0);
}

inline bool ShouldCaptureTab(bool altDown, bool ctrlDown, bool winDown) {
    return altDown && !ctrlDown && !winDown;
}

inline int AppSortKey(const AppEntry& e, HWND pin) {
    if (e.reprHwnd == pin) return INT_MIN;
    if (e.mru >= 0) return INT_MIN + 1 + e.mru;
    return (e.topmost ? kTopmostSortOffset : 0) + e.rank;
}

} // namespace logic
} // namespace apphopper
