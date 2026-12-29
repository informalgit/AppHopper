#pragma once

#include "logic.hpp"

namespace apphopper {

// Explicit GUIDs so GCC/Clang/MSVC all link without __uuidof or missing libuuid symbols.
inline constexpr GUID kIID_IDXGIDevice = {0x54ec77fa, 0x1377, 0x44e6, {0x8c, 0x32, 0x88, 0xfd, 0x5f, 0x44, 0xc8, 0x4c}};
inline constexpr GUID kIID_IDXGIDevice3 = {0x6007896c, 0x3244, 0x4afd, {0xbf, 0x18, 0xa6, 0xd3, 0xbe, 0xda, 0x50, 0x23}};
inline constexpr GUID kIID_ID2D1Factory1 = {0xbb12d362, 0xdaee, 0x4b9a, {0xaa, 0x1d, 0x14, 0xba, 0x40, 0x1c, 0xfa, 0x1f}};
inline constexpr GUID kIID_ID2D1DeviceContext = {0xe8f7fe7a, 0x191c, 0x466d, {0xad, 0x95, 0x97, 0x56, 0x78, 0xbd, 0xa9, 0x98}};
inline constexpr GUID kIID_IDWriteFactory = {0xb859ee5a, 0xd838, 0x4b5b, {0xa2, 0xe8, 0x1a, 0xdc, 0x7d, 0x93, 0xdb, 0x48}};
inline constexpr GUID kIID_IDCompositionDevice = {0xc37ea93a, 0xe7aa, 0x450d, {0xb1, 0x6f, 0x97, 0x46, 0xcb, 0x04, 0x07, 0xf3}};
inline constexpr GUID kIID_IDCompositionDesktopDevice = {0x5f4633fe, 0x1e08, 0x4cb8, {0x8c, 0x75, 0xce, 0x24, 0x33, 0x3f, 0x56, 0x02}};

inline D2D1_COLOR_F ToD2DColor(ArgbColor c) {
    return D2D1_COLOR_F{c.r / 255.0f, c.g / 255.0f, c.b / 255.0f, c.a / 255.0f};
}

inline D2D1_MATRIX_3X2_F TranslationMatrix(float x, float y) {
    return D2D1_MATRIX_3X2_F{1.0f, 0.0f, 0.0f, 1.0f, x, y};
}

struct CardSurfaceKey {
    std::wstring title;
    HICON icon = nullptr;
    bool hasThumbnail = false;
    int tileW = 0;
    int tileH = 0;
    int headerH = 0;
    int radius = 0;
    int iconSize = 0;
    int fontPx = 0;
    bool light = false;

    bool operator==(const CardSurfaceKey& o) const noexcept {
        return icon == o.icon && hasThumbnail == o.hasThumbnail && tileW == o.tileW && tileH == o.tileH &&
               headerH == o.headerH && radius == o.radius && iconSize == o.iconSize &&
               fontPx == o.fontPx && light == o.light && title == o.title;
    }
};

struct CardSurfaceKeyHash {
    size_t operator()(const CardSurfaceKey& k) const noexcept {
        size_t h = std::hash<std::wstring>{}(k.title);
        h ^= std::hash<uintptr_t>{}(reinterpret_cast<uintptr_t>(k.icon)) + 0x9e3779b9 + (h << 6) + (h >> 2);
        h ^= static_cast<size_t>(k.hasThumbnail) + (static_cast<size_t>(k.tileW) << 1) + (static_cast<size_t>(k.tileH) << 8);
        h ^= static_cast<size_t>(k.light) + (static_cast<size_t>(k.fontPx) << 4);
        return h;
    }
};

struct OverlayRenderer {
    HWND panelHwnd = nullptr;
    HWND chromeHwnd = nullptr;

    // Loaded by startup warmup or, if skipped, by the first overlay render.
    HMODULE hD3d11 = nullptr;
    HMODULE hDcomp = nullptr;
    HMODULE hD2d1 = nullptr;
    HMODULE hDwrite = nullptr;
    bool gfxInitialized = false;

    ComPtr<ID3D11Device> d3dDevice;
    ComPtr<IDXGIDevice> dxgiDevice;
    ComPtr<ID2D1Factory1> d2dFactory;
    ComPtr<ID2D1Device> d2dDevice;
    ComPtr<IDWriteFactory> dwriteFactory;
    ComPtr<IWICImagingFactory> wicFactory;
    ComPtr<IDCompositionDesktopDevice> dcompDesktop;
    ComPtr<IDCompositionDevice> dcompDevice;
    ComPtr<IDCompositionTarget> dcompTarget;
    ComPtr<IDCompositionVisual> rootVisual;
    ComPtr<IDCompositionVisual> panelBorderVisual;
    ComPtr<IDCompositionVisual> cardsContainerVisual;
    ComPtr<IDCompositionVisual> pageIndicatorVisual;
    ComPtr<IDCompositionVisual> focusRingVisual;

    // Panel Win32 state cache
    bool panelHasBounds = false, panelHasRgn = false, panelHasBg = false;
    int panelAppliedX = 0, panelAppliedY = 0, panelAppliedW = 0, panelAppliedH = 0;
    int panelRgnW = 0, panelRgnH = 0, panelRgnCorner = 0;
    ArgbColor panelBg{};

    // Border surface cache
    ComPtr<IDCompositionSurface> borderSurface;
    int borderW = 0, borderH = 0, borderRadius = 0, borderStrokeW = 0;
    bool borderLight = false;

    // Focus ring surface cache
    ComPtr<IDCompositionSurface> ringSurface;
    int ringTileW = 0, ringTileH = 0, ringMargin = 0;
    double ringScale = 0.0;
    bool ringLight = false;
    ArgbColor ringAccent{};

    // Page indicator cache
    ComPtr<IDCompositionSurface> pageSurface;
    int pageCur = -1, pageTotal = -1, pageW = 0, pagePad = 0, pageFontPx = 0;
    bool pageLight = false;

    // Card visual slots & LRU surface cache (max 64)
    static constexpr size_t kMaxCardSurfaces = 64;
    struct CachedCardSurface {
        ComPtr<IDCompositionSurface> surface;
        uint64_t lastUsed = 0;
    };
    std::unordered_map<CardSurfaceKey, CachedCardSurface, CardSurfaceKeyHash> cardCache;
    std::vector<ComPtr<IDCompositionVisual>> cardSlotVisuals;
    uint64_t cardSeq = 0;
    int surfaceBuilds = 0; // instrumented for benchmarks

    // DWrite text format cache
    ComPtr<IDWriteTextFormat> headerFormat;
    ComPtr<IDWriteInlineObject> ellipsisSign;
    ComPtr<IDWriteTextFormat> pageFormat;
    int cachedFontPx = 0;

    // DWM thumbnails
    std::vector<HTHUMBNAIL> thumbs;
    std::deque<HTHUMBNAIL> pendingUnregisterThumbs;

    // Helper: create overlay HWNDs (zero WinForms)
    bool CreateOverlayWindows(HINSTANCE hInst) {
        static const wchar_t* kPanelClass = L"AppHopperPanelWnd";
        static const wchar_t* kChromeClass = L"AppHopperChromeWnd";
        static bool classesRegistered = false;
        if (!classesRegistered) {
            WNDCLASSEXW wcPanel{};
            wcPanel.cbSize = sizeof(wcPanel);
            wcPanel.lpfnWndProc = PanelWndProc;
            wcPanel.hInstance = hInst;
            wcPanel.lpszClassName = kPanelClass;
            RegisterClassExW(&wcPanel);

            WNDCLASSEXW wcChrome{};
            wcChrome.cbSize = sizeof(wcChrome);
            wcChrome.lpfnWndProc = DefWindowProcW;
            wcChrome.hInstance = hInst;
            wcChrome.lpszClassName = kChromeClass;
            RegisterClassExW(&wcChrome);
            classesRegistered = true;
        }
        panelHwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                                    kPanelClass, L"", WS_POPUP,
                                    0, 0, 100, 100, nullptr, nullptr, hInst, this);
        if (!panelHwnd) return false;
        chromeHwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TRANSPARENT,
                                     kChromeClass, L"", WS_POPUP,
                                     0, 0, 100, 100, panelHwnd, nullptr, hInst, nullptr);
        return chromeHwnd != nullptr;
    }

    void DestroyOverlayWindows() {
        DrainPendingUnregisterThumbs();
        UnregisterThumbnails();
        ReleaseGraphics();
        if (chromeHwnd) { DestroyWindow(chromeHwnd); chromeHwnd = nullptr; }
        if (panelHwnd) { DestroyWindow(panelHwnd); panelHwnd = nullptr; }
        if (hDwrite) { FreeLibrary(hDwrite); hDwrite = nullptr; }
        if (hD2d1) { FreeLibrary(hD2d1); hD2d1 = nullptr; }
        if (hDcomp) { FreeLibrary(hDcomp); hDcomp = nullptr; }
        if (hD3d11) { FreeLibrary(hD3d11); hD3d11 = nullptr; }
    }

    static LRESULT CALLBACK PanelWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
        if (msg == WM_NCCREATE) {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
            return TRUE;
        }
        auto* self = reinterpret_cast<OverlayRenderer*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (msg == WM_ERASEBKGND && self) {
            HDC hdc = reinterpret_cast<HDC>(wp);
            RECT rc{};
            GetClientRect(hwnd, &rc);
            HBRUSH br = CreateSolidBrush(self->panelBg.ToColorRef());
            FillRect(hdc, &rc, br);
            DeleteObject(br);
            return 1;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    bool EnsureGraphics() {
        if (gfxInitialized && dcompDevice && d2dDevice && dwriteFactory) return true;
        ReleaseGraphics();

        if (!hD3d11) hD3d11 = LoadLibraryW(L"d3d11.dll");
        if (!hDcomp) hDcomp = LoadLibraryW(L"dcomp.dll");
        if (!hD2d1) hD2d1 = LoadLibraryW(L"d2d1.dll");
        if (!hDwrite) hDwrite = LoadLibraryW(L"dwrite.dll");
        if (!hD3d11 || !hDcomp || !hD2d1 || !hDwrite) return false;

        using PFN_D3D11CreateDevice = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT,
                                                       const D3D_FEATURE_LEVEL*, UINT, UINT,
                                                       ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
        using PFN_D2D1CreateFactory = HRESULT(WINAPI*)(D2D1_FACTORY_TYPE, REFIID, const D2D1_FACTORY_OPTIONS*, void**);
        using PFN_DWriteCreateFactory = HRESULT(WINAPI*)(DWRITE_FACTORY_TYPE, REFIID, IUnknown**);
        using PFN_DCompositionCreateDevice2 = HRESULT(WINAPI*)(IUnknown*, REFIID, void**);
        using PFN_DCompositionCreateDevice = HRESULT(WINAPI*)(IDXGIDevice*, REFIID, void**);

        auto pD3D11CreateDevice = reinterpret_cast<PFN_D3D11CreateDevice>(GetProcAddress(hD3d11, "D3D11CreateDevice"));
        auto pD2D1CreateFactory = reinterpret_cast<PFN_D2D1CreateFactory>(GetProcAddress(hD2d1, "D2D1CreateFactory"));
        auto pDWriteCreateFactory = reinterpret_cast<PFN_DWriteCreateFactory>(GetProcAddress(hDwrite, "DWriteCreateFactory"));
        auto pDCompCreateDevice2 = reinterpret_cast<PFN_DCompositionCreateDevice2>(GetProcAddress(hDcomp, "DCompositionCreateDevice2"));
        auto pDCompCreateDevice = reinterpret_cast<PFN_DCompositionCreateDevice>(GetProcAddress(hDcomp, "DCompositionCreateDevice"));
        if (!pD3D11CreateDevice || !pD2D1CreateFactory || !pDWriteCreateFactory) return false;

        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        D3D_FEATURE_LEVEL flOut{};
        HRESULT hr = pD3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, nullptr, 0,
                                        D3D11_SDK_VERSION, d3dDevice.Put(), &flOut, nullptr);
        if (FAILED(hr)) {
            hr = pD3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, flags, nullptr, 0,
                                    D3D11_SDK_VERSION, d3dDevice.Put(), &flOut, nullptr);
        }
        if (FAILED(hr) || !d3dDevice) { ReleaseGraphics(); return false; }

        if (FAILED(d3dDevice->QueryInterface(kIID_IDXGIDevice, dxgiDevice.PutVoid()))) { ReleaseGraphics(); return false; }
        if (FAILED(pD2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, kIID_ID2D1Factory1, nullptr, d2dFactory.PutVoid()))) {
            ReleaseGraphics(); return false;
        }
        if (FAILED(d2dFactory->CreateDevice(dxgiDevice.Get(), d2dDevice.Put()))) { ReleaseGraphics(); return false; }
        if (FAILED(pDWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, kIID_IDWriteFactory,
                                        reinterpret_cast<IUnknown**>(dwriteFactory.Put())))) {
            ReleaseGraphics(); return false;
        }
        CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
                         IID_IWICImagingFactory, wicFactory.PutVoid());

        if (pDCompCreateDevice2) {
            hr = pDCompCreateDevice2(d2dDevice.Get(), kIID_IDCompositionDesktopDevice, dcompDesktop.PutVoid());
            if (SUCCEEDED(hr) && dcompDesktop) {
                dcompDesktop->QueryInterface(kIID_IDCompositionDevice, dcompDevice.PutVoid());
            }
        }
        if (!dcompDevice && pDCompCreateDevice) {
            hr = pDCompCreateDevice(dxgiDevice.Get(), kIID_IDCompositionDevice, dcompDevice.PutVoid());
        }
        if (!dcompDevice) { ReleaseGraphics(); return false; }

        if (dcompDesktop) {
            hr = dcompDesktop->CreateTargetForHwnd(chromeHwnd, TRUE, dcompTarget.Put());
        } else {
            hr = dcompDevice->CreateTargetForHwnd(chromeHwnd, TRUE, dcompTarget.Put());
        }
        if (FAILED(hr) || !dcompTarget) { ReleaseGraphics(); return false; }

        if (FAILED(dcompDevice->CreateVisual(rootVisual.Put())) ||
            FAILED(dcompDevice->CreateVisual(panelBorderVisual.Put())) ||
            FAILED(dcompDevice->CreateVisual(cardsContainerVisual.Put())) ||
            FAILED(dcompDevice->CreateVisual(pageIndicatorVisual.Put())) ||
            FAILED(dcompDevice->CreateVisual(focusRingVisual.Put()))) {
            ReleaseGraphics(); return false;
        }

        dcompTarget->SetRoot(rootVisual.Get());
        rootVisual->AddVisual(panelBorderVisual.Get(), FALSE, nullptr);
        rootVisual->AddVisual(cardsContainerVisual.Get(), TRUE, panelBorderVisual.Get());
        rootVisual->AddVisual(pageIndicatorVisual.Get(), TRUE, cardsContainerVisual.Get());
        rootVisual->AddVisual(focusRingVisual.Get(), TRUE, pageIndicatorVisual.Get());

        gfxInitialized = true;
        return true;
    }

    void ReleaseGraphics() {
        gfxInitialized = false;
        cardCache.clear();
        cardSlotVisuals.clear();
        borderSurface.Reset();
        ringSurface.Reset();
        pageSurface.Reset();
        headerFormat.Reset();
        ellipsisSign.Reset();
        pageFormat.Reset();
        cachedFontPx = 0;
        borderW = borderH = 0;
        ringTileW = ringTileH = 0;
        pageTotal = -1;
        focusRingVisual.Reset();
        pageIndicatorVisual.Reset();
        cardsContainerVisual.Reset();
        panelBorderVisual.Reset();
        rootVisual.Reset();
        dcompTarget.Reset();
        dcompDevice.Reset();
        dcompDesktop.Reset();
        wicFactory.Reset();
        dwriteFactory.Reset();
        d2dDevice.Reset();
        d2dFactory.Reset();
        dxgiDevice.Reset();
        d3dDevice.Reset();
    }

    void InvalidateCache() {
        panelHasBounds = false;
        panelHasRgn = false;
        borderW = borderH = 0;
        ringTileW = ringTileH = 0;
        pageTotal = -1;
        cardCache.clear();
    }

    void TrimGraphics() {
        if (!dxgiDevice) return;
        ComPtr<IDXGIDevice3> d3;
        if (SUCCEEDED(dxgiDevice->QueryInterface(kIID_IDXGIDevice3, d3.PutVoid())) && d3) {
            d3->Trim();
        }
    }

    void EnsureTextFormats(double scale) {
        int fontPx = std::max(1, logic::Scaled(scale, 14));
        if (headerFormat && pageFormat && cachedFontPx == fontPx) return;
        headerFormat.Reset();
        ellipsisSign.Reset();
        pageFormat.Reset();
        cachedFontPx = fontPx;
        if (!dwriteFactory) return;

        dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
                                        DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                                        static_cast<float>(fontPx), L"en-us", headerFormat.Put());
        if (headerFormat) {
            headerFormat->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
            headerFormat->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            dwriteFactory->CreateEllipsisTrimmingSign(headerFormat.Get(), ellipsisSign.Put());
            DWRITE_TRIMMING trim{DWRITE_TRIMMING_GRANULARITY_CHARACTER, 0, 0};
            headerFormat->SetTrimming(&trim, ellipsisSign.Get());
        }

        dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
                                        DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                                        static_cast<float>(fontPx), L"en-us", pageFormat.Put());
        if (pageFormat) {
            pageFormat->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
            pageFormat->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_FAR);
            pageFormat->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
        }
    }

    HRESULT CreateSurface(int w, int h, ComPtr<IDCompositionSurface>& out) {
        UINT uw = static_cast<UINT>(std::max(1, w));
        UINT uh = static_cast<UINT>(std::max(1, h));
        if (dcompDesktop) {
            return dcompDesktop->CreateSurface(uw, uh, DXGI_FORMAT_B8G8R8A8_UNORM,
                                               DXGI_ALPHA_MODE_PREMULTIPLIED, out.Put());
        }
        return dcompDevice->CreateSurface(uw, uh, DXGI_FORMAT_B8G8R8A8_UNORM,
                                          DXGI_ALPHA_MODE_PREMULTIPLIED, out.Put());
    }

    bool HandleDCompError(HRESULT hr) {
        if (SUCCEEDED(hr)) return true;
        ReleaseGraphics();
        return false;
    }

    bool EnsureBorderSurface(const logic::OverlayLayout& L, bool light) {
        int strokeW = std::max(1, logic::Scaled(L.scale, 1));
        int radius = logic::Scaled(L.scale, 8);
        if (borderSurface && borderW == L.panelW && borderH == L.panelH &&
            borderRadius == radius && borderStrokeW == strokeW && borderLight == light) {
            return true;
        }
        if (!HandleDCompError(CreateSurface(L.panelW, L.panelH, borderSurface))) return false;
        ComPtr<ID2D1DeviceContext> dc;
        POINT offset{};
        HRESULT hr = borderSurface->BeginDraw(nullptr, kIID_ID2D1DeviceContext, dc.PutVoid(), &offset);
        if (!HandleDCompError(hr) || !dc) return false;
        dc->SetTransform(TranslationMatrix(static_cast<float>(offset.x), static_cast<float>(offset.y)));
        dc->Clear(D2D1_COLOR_F{0, 0, 0, 0});
        ComPtr<ID2D1SolidColorBrush> br;
        dc->CreateSolidColorBrush(ToD2DColor(PanelStrokeC(light)), br.Put());
        if (br) {
            float half = strokeW * 0.5f;
            D2D1_ROUNDED_RECT rr{D2D1_RECT_F{half, half, L.panelW - half, L.panelH - half},
                                 static_cast<float>(radius), static_cast<float>(radius)};
            dc->DrawRoundedRectangle(&rr, br.Get(), static_cast<float>(strokeW));
        }
        hr = borderSurface->EndDraw();
        if (!HandleDCompError(hr)) return false;
        panelBorderVisual->SetContent(borderSurface.Get());
        borderW = L.panelW; borderH = L.panelH; borderRadius = radius; borderStrokeW = strokeW; borderLight = light;
        return true;
    }

    bool EnsureFocusRingSurface(const logic::OverlayLayout& L, bool light, ArgbColor accent, int& outMargin) {
        int gPad = logic::Scaled(L.scale, 6);
        int gOut = gPad + logic::Scaled(L.scale, 2);
        int ringW = std::max(2, logic::Scaled(L.scale, 4));
        int shadowW = std::max(1, logic::Scaled(L.scale, 1));
        int margin = gOut + (ringW + 1) / 2 + 3;
        outMargin = margin;
        if (ringSurface && ringTileW == L.tileW && ringTileH == L.tileH &&
            ringMargin == margin && ringLight == light && ringAccent == accent) {
            return true;
        }
        int sw = L.tileW + 2 * margin;
        int sh = L.tileH + 2 * margin;
        if (!HandleDCompError(CreateSurface(sw, sh, ringSurface))) return false;
        ComPtr<ID2D1DeviceContext> dc;
        POINT offset{};
        HRESULT hr = ringSurface->BeginDraw(nullptr, kIID_ID2D1DeviceContext, dc.PutVoid(), &offset);
        if (!HandleDCompError(hr) || !dc) return false;
        dc->SetTransform(TranslationMatrix(static_cast<float>(offset.x), static_cast<float>(offset.y)));
        dc->Clear(D2D1_COLOR_F{0, 0, 0, 0});

        int outerR = logic::Scaled(L.scale, 18);
        int innerR = std::max(1, outerR - logic::Scaled(L.scale, 2));
        ComPtr<ID2D1SolidColorBrush> shBr, acBr;
        dc->CreateSolidColorBrush(ToD2DColor(FocusShadowC(light)), shBr.Put());
        dc->CreateSolidColorBrush(ToD2DColor(accent), acBr.Put());
        if (shBr) {
            D2D1_ROUNDED_RECT rrIn{
                D2D1_RECT_F{static_cast<float>(margin - gPad), static_cast<float>(margin - gPad),
                            static_cast<float>(margin + L.tileW + gPad), static_cast<float>(margin + L.tileH + gPad)},
                static_cast<float>(innerR), static_cast<float>(innerR)};
            dc->DrawRoundedRectangle(&rrIn, shBr.Get(), static_cast<float>(shadowW));
        }
        if (acBr) {
            D2D1_ROUNDED_RECT rrOut{
                D2D1_RECT_F{static_cast<float>(margin - gOut), static_cast<float>(margin - gOut),
                            static_cast<float>(margin + L.tileW + gOut), static_cast<float>(margin + L.tileH + gOut)},
                static_cast<float>(outerR), static_cast<float>(outerR)};
            dc->DrawRoundedRectangle(&rrOut, acBr.Get(), static_cast<float>(ringW));
        }
        hr = ringSurface->EndDraw();
        if (!HandleDCompError(hr)) return false;
        focusRingVisual->SetContent(ringSurface.Get());
        ringTileW = L.tileW; ringTileH = L.tileH; ringMargin = margin;
        ringScale = L.scale; ringLight = light; ringAccent = accent;
        return true;
    }

    ComPtr<ID2D1Bitmap> CreateD2DBitmapFromHIcon(ID2D1DeviceContext* dc, HICON hIcon, int size) {
        ComPtr<ID2D1Bitmap> empty;
        if (!dc || !wicFactory || !hIcon || size <= 0) return empty;
        ComPtr<IWICBitmap> wicBmp;
        if (FAILED(wicFactory->CreateBitmapFromHICON(hIcon, wicBmp.Put())) || !wicBmp) return empty;
        ComPtr<IWICBitmapScaler> scaler;
        ComPtr<IWICBitmapSource> src;
        UINT ow = 0, oh = 0;
        wicBmp->GetSize(&ow, &oh);
        if (ow != static_cast<UINT>(size) || oh != static_cast<UINT>(size)) {
            if (SUCCEEDED(wicFactory->CreateBitmapScaler(scaler.Put())) && scaler) {
                if (SUCCEEDED(scaler->Initialize(wicBmp.Get(), static_cast<UINT>(size), static_cast<UINT>(size),
                                                 WICBitmapInterpolationModeFant))) {
                    scaler->QueryInterface(IID_IWICBitmapSource, src.PutVoid());
                }
            }
        }
        if (!src) wicBmp->QueryInterface(IID_IWICBitmapSource, src.PutVoid());
        ComPtr<IWICFormatConverter> conv;
        if (FAILED(wicFactory->CreateFormatConverter(conv.Put())) || !conv) return empty;
        if (FAILED(conv->Initialize(src.Get(), GUID_WICPixelFormat32bppPBGRA,
                                    WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) {
            return empty;
        }
        ComPtr<ID2D1Bitmap> bmp;
        dc->CreateBitmapFromWicBitmap(conv.Get(), nullptr, bmp.Put());
        return bmp;
    }

    IDCompositionSurface* GetOrCreateCardSurface(const AppEntry& app, const logic::OverlayLayout& L, bool light) {
        std::wstring title = app.title.empty() ? FileNameOf(app.exe) : app.title;
        int fontPx = std::max(1, logic::Scaled(L.scale, 14));
        CardSurfaceKey key{title, app.icon, app.thumb != nullptr, L.tileW, L.tileH, L.headerH, L.radius, L.iconSize, fontPx, light};
        auto it = cardCache.find(key);
        if (it != cardCache.end()) {
            it->second.lastUsed = ++cardSeq;
            return it->second.surface.Get();
        }
        if (cardCache.size() >= kMaxCardSurfaces) {
            auto victim = cardCache.begin();
            for (auto cur = cardCache.begin(); cur != cardCache.end(); ++cur) {
                if (cur->second.lastUsed < victim->second.lastUsed) victim = cur;
            }
            cardCache.erase(victim);
        }

        int pvInset = logic::Scaled(L.scale, 1);
        int strokeW = std::max(1, pvInset);
        int pad = strokeW + 1;
        int sw = L.tileW + 2 * pad;
        int sh = L.tileH + 2 * pad;
        ComPtr<IDCompositionSurface> surf;
        if (!HandleDCompError(CreateSurface(sw, sh, surf))) return nullptr;

        ComPtr<ID2D1DeviceContext> dc;
        POINT offset{};
        HRESULT hr = surf->BeginDraw(nullptr, kIID_ID2D1DeviceContext, dc.PutVoid(), &offset);
        if (!HandleDCompError(hr) || !dc) return nullptr;
        surfaceBuilds++;
        dc->SetTransform(TranslationMatrix(static_cast<float>(offset.x), static_cast<float>(offset.y)));
        dc->Clear(D2D1_COLOR_F{0, 0, 0, 0});

        D2D1_ROUNDED_RECT cardRR{
            D2D1_RECT_F{static_cast<float>(pad), static_cast<float>(pad),
                        static_cast<float>(pad + L.tileW), static_cast<float>(pad + L.tileH)},
            static_cast<float>(L.radius), static_cast<float>(L.radius)};
        ComPtr<ID2D1SolidColorBrush> fillBr, strokeBr, solidBr, textBr;
        dc->CreateSolidColorBrush(ToD2DColor(CardColor(light)), fillBr.Put());
        dc->CreateSolidColorBrush(ToD2DColor(CardStrokeC(light)), strokeBr.Put());
        dc->CreateSolidColorBrush(ToD2DColor(CardSolid(light)), solidBr.Put());
        dc->CreateSolidColorBrush(ToD2DColor(HeaderTextC(light)), textBr.Put());

        if (fillBr) dc->FillRoundedRectangle(&cardRR, fillBr.Get());
        if (strokeBr) dc->DrawRoundedRectangle(&cardRR, strokeBr.Get(), static_cast<float>(strokeW));

        int pw = L.tileW - 2 * pvInset;
        int ph = L.tileH - pvInset - L.headerH;
        if (pw > 0 && ph > 0) {
            ComPtr<ID2D1RoundedRectangleGeometry> clipGeom;
            if (SUCCEEDED(d2dFactory->CreateRoundedRectangleGeometry(&cardRR, clipGeom.Put())) && clipGeom) {
                ComPtr<ID2D1Layer> layer;
                dc->CreateLayer(nullptr, layer.Put());
                if (layer) {
                    D2D1_LAYER_PARAMETERS lp = D2D1::LayerParameters(D2D1::InfiniteRect(), clipGeom.Get());
                    dc->PushLayer(&lp, layer.Get());
                    D2D1_RECT_F pvRect{static_cast<float>(pad + pvInset), static_cast<float>(pad + L.headerH),
                                       static_cast<float>(pad + pvInset + pw), static_cast<float>(pad + L.headerH + ph)};
                    if (solidBr) dc->FillRectangle(&pvRect, solidBr.Get());
                    dc->PopLayer();
                }
            }
            if (app.thumb != nullptr) {
                // Carve transparent cutout with bottom rounded corners for DWM thumbnail underneath
                ComPtr<ID2D1PathGeometry> holeGeom;
                if (SUCCEEDED(d2dFactory->CreatePathGeometry(holeGeom.Put())) && holeGeom) {
                    ComPtr<ID2D1GeometrySink> sink;
                    if (SUCCEEDED(holeGeom->Open(sink.Put())) && sink) {
                        float left = static_cast<float>(pad + pvInset);
                        float top = static_cast<float>(pad + L.headerH);
                        float right = left + pw;
                        float bottom = top + ph;
                        float rad = static_cast<float>(L.radius);
                        if (2 * rad >= pw || 2 * rad >= ph) {
                            sink->BeginFigure(D2D1_POINT_2F{left, top}, D2D1_FIGURE_BEGIN_FILLED);
                            sink->AddLine(D2D1_POINT_2F{right, top});
                            sink->AddLine(D2D1_POINT_2F{right, bottom});
                            sink->AddLine(D2D1_POINT_2F{left, bottom});
                            sink->EndFigure(D2D1_FIGURE_END_CLOSED);
                        } else {
                            sink->BeginFigure(D2D1_POINT_2F{left, top}, D2D1_FIGURE_BEGIN_FILLED);
                            sink->AddLine(D2D1_POINT_2F{right, top});
                            sink->AddLine(D2D1_POINT_2F{right, bottom - rad});
                            sink->AddArc(D2D1_ARC_SEGMENT{D2D1_POINT_2F{right - rad, bottom}, D2D1_SIZE_F{rad, rad},
                                                          0.0f, D2D1_SWEEP_DIRECTION_CLOCKWISE, D2D1_ARC_SIZE_SMALL});
                            sink->AddLine(D2D1_POINT_2F{left + rad, bottom});
                            sink->AddArc(D2D1_ARC_SEGMENT{D2D1_POINT_2F{left, bottom - rad}, D2D1_SIZE_F{rad, rad},
                                                          0.0f, D2D1_SWEEP_DIRECTION_CLOCKWISE, D2D1_ARC_SIZE_SMALL});
                            sink->EndFigure(D2D1_FIGURE_END_CLOSED);
                        }
                        sink->Close();
                        ComPtr<ID2D1SolidColorBrush> clearBr;
                        dc->CreateSolidColorBrush(D2D1_COLOR_F{0, 0, 0, 0}, clearBr.Put());
                        if (clearBr) {
                            dc->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_COPY);
                            dc->FillGeometry(holeGeom.Get(), clearBr.Get());
                            dc->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_SOURCE_OVER);
                        }
                    }
                }
            }
        }

        // Header icon + DirectWrite title
        int hdrMargin = logic::Scaled(L.scale, 12);
        int textLeft = pad + hdrMargin;
        int textRight = pad + L.tileW - hdrMargin;
        if (app.icon) {
            int iy = pad + (L.headerH - L.iconSize) / 2;
            ComPtr<ID2D1Bitmap> iconBmp = CreateD2DBitmapFromHIcon(dc.Get(), app.icon, L.iconSize);
            if (iconBmp) {
                D2D1_RECT_F dst{static_cast<float>(textLeft), static_cast<float>(iy),
                                static_cast<float>(textLeft + L.iconSize), static_cast<float>(iy + L.iconSize)};
                dc->DrawBitmap(iconBmp.Get(), &dst);
            }
            textLeft += L.iconSize + logic::Scaled(L.scale, 8);
        }
        if (headerFormat && textBr && textRight > textLeft) {
            D2D1_RECT_F txtRc{static_cast<float>(textLeft), static_cast<float>(pad),
                              static_cast<float>(textRight), static_cast<float>(pad + L.headerH)};
            dc->DrawText(title.c_str(), static_cast<UINT32>(title.size()), headerFormat.Get(),
                         &txtRc, textBr.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }

        hr = surf->EndDraw();
        if (!HandleDCompError(hr)) return nullptr;

        IDCompositionSurface* raw = surf.Get();
        cardCache[std::move(key)] = CachedCardSurface{std::move(surf), ++cardSeq};
        return raw;
    }

    bool EnsurePageIndicator(const logic::OverlayLayout& L, int pageStart, int totalApps, bool light) {
        int size = std::max(1, L.pageSize);
        int totalPages = (totalApps + size - 1) / size;
        if (totalPages <= 1) {
            pageIndicatorVisual->SetContent(nullptr);
            pageTotal = totalPages;
            return true;
        }
        int cur = pageStart / size + 1;
        int fontPx = std::max(1, logic::Scaled(L.scale, 14));
        if (pageSurface && pageCur == cur && pageTotal == totalPages &&
            pageW == L.panelW && pagePad == L.pad && pageFontPx == fontPx && pageLight == light) {
            pageIndicatorVisual->SetContent(pageSurface.Get());
            pageIndicatorVisual->SetOffsetX(0.0f);
            pageIndicatorVisual->SetOffsetY(static_cast<float>(L.panelH - L.pad));
            return true;
        }
        int w = std::max(1, L.panelW - 2 * L.pad);
        int h = std::max(1, L.pad);
        if (!HandleDCompError(CreateSurface(w, h, pageSurface))) return false;
        ComPtr<ID2D1DeviceContext> dc;
        POINT offset{};
        HRESULT hr = pageSurface->BeginDraw(nullptr, kIID_ID2D1DeviceContext, dc.PutVoid(), &offset);
        if (!HandleDCompError(hr) || !dc) return false;
        dc->SetTransform(TranslationMatrix(static_cast<float>(offset.x), static_cast<float>(offset.y)));
        dc->Clear(D2D1_COLOR_F{0, 0, 0, 0});
        ComPtr<ID2D1SolidColorBrush> br;
        dc->CreateSolidColorBrush(ToD2DColor(HeaderTextC(light)), br.Put());
        if (pageFormat && br) {
            wchar_t buf[32];
            int n = std::swprintf(buf, 32, L"%d / %d", cur, totalPages);
            D2D1_RECT_F rc{0.0f, 0.0f, static_cast<float>(w), static_cast<float>(h)};
            dc->DrawText(buf, static_cast<UINT32>(std::max(0, n)), pageFormat.Get(), &rc, br.Get());
        }
        hr = pageSurface->EndDraw();
        if (!HandleDCompError(hr)) return false;
        pageIndicatorVisual->SetContent(pageSurface.Get());
        pageIndicatorVisual->SetOffsetX(static_cast<float>(L.pad));
        pageIndicatorVisual->SetOffsetY(static_cast<float>(L.panelH - L.pad));
        pageCur = cur; pageTotal = totalPages; pageW = L.panelW; pagePad = L.pad; pageFontPx = fontPx; pageLight = light;
        return true;
    }

    void PreparePanel(const logic::OverlayLayout& L, bool light, bool applyBoundsAndRegion = true) {
        if (!panelHwnd || !IsWindow(panelHwnd)) return;
        ArgbColor bg = PanelFillC(light);
        if (!panelHasBg || panelBg != bg) {
            panelBg = bg;
            panelHasBg = true;
            InvalidateRect(panelHwnd, nullptr, TRUE);
        }
        if (!applyBoundsAndRegion) return;
        if (!panelHasBounds || L.panelX != panelAppliedX || L.panelY != panelAppliedY ||
            L.panelW != panelAppliedW || L.panelH != panelAppliedH) {
            SetWindowPos(panelHwnd, nullptr, L.panelX, L.panelY, L.panelW, L.panelH, SWP_NOACTIVATE | SWP_NOZORDER);
            SetWindowPos(chromeHwnd, nullptr, L.panelX, L.panelY, L.panelW, L.panelH, SWP_NOACTIVATE | SWP_NOZORDER);
            panelAppliedX = L.panelX; panelAppliedY = L.panelY;
            panelAppliedW = L.panelW; panelAppliedH = L.panelH;
            panelHasBounds = true;
        }
        EnsurePanelRegion(L);
    }

    void EnsurePanelRegion(const logic::OverlayLayout& L) {
        if (!panelHwnd) return;
        int corner = 2 * logic::Scaled(L.scale, 8);
        if (!panelHasRgn || L.panelW != panelRgnW || L.panelH != panelRgnH || corner != panelRgnCorner) {
            HRGN rgn = CreateRoundRectRgn(0, 0, L.panelW + 1, L.panelH + 1, corner, corner);
            if (rgn) {
                if (SetWindowRgn(panelHwnd, rgn, FALSE)) {
                    panelRgnW = L.panelW; panelRgnH = L.panelH; panelRgnCorner = corner;
                    panelHasRgn = true;
                } else {
                    DeleteObject(rgn);
                }
            }
        }
    }

    struct RenderStats {
        int64_t prepareUs = 0, cardsUs = 0, commitUs = 0;
        int builds = 0;
    };

    bool RenderFullVisualTree(const std::vector<AppEntry>& apps, const logic::OverlayLayout& L,
                              int pageStart, int selectedIndex, bool light, ArgbColor accent, RenderStats* stats = nullptr) {
        int64_t begin = stats ? QpcNow() : 0;
        int before = surfaceBuilds;
        if (!EnsureGraphics()) return false;
        EnsureTextFormats(L.scale);
        if (!EnsureBorderSurface(L, light)) return false;

        int ringMargin = 0;
        if (!EnsureFocusRingSurface(L, light, accent, ringMargin)) return false;

        int strokeW = std::max(1, logic::Scaled(L.scale, 1));
        int pad = strokeW + 1;
        int pageEnd = std::min(pageStart + L.pageSize, static_cast<int>(apps.size()));
        size_t neededSlots = static_cast<size_t>(std::max(0, pageEnd - pageStart));

        while (cardSlotVisuals.size() < neededSlots) {
            ComPtr<IDCompositionVisual> v;
            if (FAILED(dcompDevice->CreateVisual(v.Put()))) return false;
            cardsContainerVisual->AddVisual(v.Get(), FALSE, nullptr);
            cardSlotVisuals.push_back(std::move(v));
        }

        int64_t cards = stats ? QpcNow() : 0;
        for (size_t slot = 0; slot < cardSlotVisuals.size(); slot++) {
            if (slot < neededSlots) {
                const AppEntry& app = apps[static_cast<size_t>(pageStart) + slot];
                RECT tile = logic::TileRect(L, static_cast<int>(slot));
                IDCompositionSurface* surf = GetOrCreateCardSurface(app, L, light);
                cardSlotVisuals[slot]->SetContent(surf);
                cardSlotVisuals[slot]->SetOffsetX(static_cast<float>(tile.left - pad));
                cardSlotVisuals[slot]->SetOffsetY(static_cast<float>(tile.top - pad));
            } else {
                cardSlotVisuals[slot]->SetContent(nullptr);
            }
        }

        int64_t cardsEnd = stats ? QpcNow() : 0;
        EnsurePageIndicator(L, pageStart, static_cast<int>(apps.size()), light);

        if (selectedIndex >= pageStart && selectedIndex < pageEnd) {
            int slot = selectedIndex - pageStart;
            RECT tile = logic::TileRect(L, slot);
            focusRingVisual->SetContent(ringSurface.Get());
            focusRingVisual->SetOffsetX(static_cast<float>(tile.left - ringMargin));
            focusRingVisual->SetOffsetY(static_cast<float>(tile.top - ringMargin));
        } else {
            focusRingVisual->SetContent(nullptr);
        }

        int64_t submit = stats ? QpcNow() : 0;
        bool ok = HandleDCompError(dcompDevice->Commit());
        if (stats) {
            stats->commitUs = QpcToUs(QpcNow() - submit);
            stats->cardsUs = QpcToUs(cardsEnd - cards);
            stats->prepareUs = QpcToUs(cards - begin + submit - cardsEnd);
            stats->builds = surfaceBuilds - before;
        }
        return ok;
    }

    // P1 fast path: moving selection on same page only updates Visual offset + Commit()!
    bool MoveFocusRing(const logic::OverlayLayout& L, int pageStart, int pageEnd, int selectedIndex) {
        if (!gfxInitialized || !dcompDevice || !focusRingVisual) return false;
        if (selectedIndex >= pageStart && selectedIndex < pageEnd) {
            int slot = selectedIndex - pageStart;
            RECT tile = logic::TileRect(L, slot);
            focusRingVisual->SetOffsetX(static_cast<float>(tile.left - ringMargin));
            focusRingVisual->SetOffsetY(static_cast<float>(tile.top - ringMargin));
        } else {
            focusRingVisual->SetContent(nullptr);
        }
        return HandleDCompError(dcompDevice->Commit());
    }

    void DrainPendingUnregisterThumbs() {
        while (!pendingUnregisterThumbs.empty()) {
            HTHUMBNAIL t = pendingUnregisterThumbs.front();
            pendingUnregisterThumbs.pop_front();
            if (t) DwmUnregisterThumbnail(t);
        }
    }

    void UnregisterThumbnails(std::vector<AppEntry>* apps = nullptr) {
        for (HTHUMBNAIL t : thumbs) {
            if (t) DwmUnregisterThumbnail(t);
        }
        thumbs.clear();
        if (apps) {
            for (auto& e : *apps) e.thumb = nullptr;
        }
    }

    void RegisterThumbnails(std::vector<AppEntry>& apps, const logic::OverlayLayout& L, int pageStart) {
        DrainPendingUnregisterThumbs();
        UnregisterThumbnails(&apps);
        int pageEnd = std::min(pageStart + L.pageSize, static_cast<int>(apps.size()));
        for (int i = pageStart, slot = 0; i < pageEnd; ++i, ++slot) {
            AppEntry& app = apps[static_cast<size_t>(i)];
            RECT tile = logic::TileRect(L, slot);
            RECT pv = logic::PreviewRect(L, tile);
            app.thumb = nullptr;
            if (IsCloaked(app.reprHwnd)) continue;
            HTHUMBNAIL tid = nullptr;
            if (FAILED(DwmRegisterThumbnail(panelHwnd, app.reprHwnd, &tid)) || !tid) continue;
            thumbs.push_back(tid);

            RECT client{};
            SIZE srcSize{};
            bool clientOnly = !IsIconic(app.reprHwnd) && GetClientRect(app.reprHwnd, &client) &&
                              (client.right - client.left) > 0 && (client.bottom - client.top) > 0;
            if (clientOnly) {
                srcSize.cx = client.right - client.left;
                srcSize.cy = client.bottom - client.top;
            } else if (FAILED(DwmQueryThumbnailSourceSize(tid, &srcSize))) {
                srcSize.cx = 0;
                srcSize.cy = 0;
            }
            if (srcSize.cx <= 0 || srcSize.cy <= 0) {
                DwmUnregisterThumbnail(tid);
                thumbs.pop_back();
                continue;
            }
            app.thumb = tid;

            RECT avail{0, 0, srcSize.cx, srcSize.cy};
            if (clientOnly) {
                int ix = std::min<int>(2, (avail.right - avail.left) / 4);
                int iy = std::min<int>(2, (avail.bottom - avail.top) / 4);
                avail.left += ix; avail.right -= ix;
                avail.top += iy; avail.bottom -= iy;
            }
            RECT rcSrc = logic::CoverSource(pv, avail);
            DWM_THUMBNAIL_PROPERTIES props{};
            props.dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY;
            props.rcDestination = pv;
            props.rcSource = rcSrc;
            props.opacity = 255;
            props.fVisible = TRUE;
            props.fSourceClientAreaOnly = clientOnly ? TRUE : FALSE;
            DwmUpdateThumbnailProperties(tid, &props);
        }
    }

    static bool IsWindowBuriedBelow(HWND target, HWND other) {
        if (!target || !other || target == other) return false;
        for (HWND cur = GetWindow(target, GW_HWNDPREV); cur; cur = GetWindow(cur, GW_HWNDPREV)) {
            if (cur == other) return true;
        }
        return false;
    }

    void PromoteOverlayTopmost(bool bounce) {
        if (!panelHwnd || !chromeHwnd) return;
        constexpr UINT kZFlags = SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE;
        if (bounce) {
            SetWindowPos(panelHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, kZFlags);
        }
        SetWindowPos(panelHwnd, HWND_TOPMOST, 0, 0, 0, 0, kZFlags);
        SetWindowPos(chromeHwnd, HWND_TOPMOST, 0, 0, 0, 0, kZFlags | SWP_NOOWNERZORDER);
    }

    bool EnsureOverlayTopmost(const logic::OverlayLayout& L, HWND fgRef, bool show, bool placed) {
        if (!panelHwnd || !chromeHwnd) return false;
        auto stillCompromised = [&]() {
            bool panelTm = (GetWindowLongW(panelHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
            bool chromeTm = (GetWindowLongW(chromeHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
            if (!panelTm || !chromeTm) return true;
            if (IsWindowBuriedBelow(chromeHwnd, panelHwnd)) return true;
            HWND checkRef = fgRef ? fgRef : GetForegroundWindow();
            if (checkRef && checkRef != panelHwnd && checkRef != chromeHwnd && IsWindowBuriedBelow(panelHwnd, checkRef)) {
                return true;
            }
            HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
            if (tray && IsWindowVisible(tray) && IsWindowBuriedBelow(panelHwnd, tray)) {
                return true;
            }
            return false;
        };

        if (stillCompromised()) {
            PromoteOverlayTopmost(false);
        }

        if (show) {
            UINT showFlags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW | (placed ? (SWP_NOSIZE | SWP_NOMOVE) : 0u);
            HDWP hdwp = BeginDeferWindowPos(2);
            if (hdwp) {
                hdwp = DeferWindowPos(hdwp, chromeHwnd, nullptr, L.panelX, L.panelY, L.panelW, L.panelH, showFlags);
                if (hdwp) hdwp = DeferWindowPos(hdwp, panelHwnd, nullptr, L.panelX, L.panelY, L.panelW, L.panelH, showFlags);
                if (!hdwp || !EndDeferWindowPos(hdwp)) hdwp = nullptr;
            }
            if (!hdwp) {
                SetWindowPos(chromeHwnd, nullptr, L.panelX, L.panelY, L.panelW, L.panelH, showFlags);
                SetWindowPos(panelHwnd, nullptr, L.panelX, L.panelY, L.panelW, L.panelH, showFlags);
            }
        }

        if (stillCompromised()) {
            PromoteOverlayTopmost(true);
        }
        return !stillCompromised();
    }

    bool RevealOverlay(const logic::OverlayLayout& L, HWND fgRef = nullptr) {
        if (!panelHwnd || !chromeHwnd) return false;
        EnsurePanelRegion(L);
        bool placed = panelHasBounds && panelAppliedX == L.panelX && panelAppliedY == L.panelY &&
                      panelAppliedW == L.panelW && panelAppliedH == L.panelH;
        bool ok = EnsureOverlayTopmost(L, fgRef, true, placed);
        panelAppliedX = L.panelX; panelAppliedY = L.panelY;
        panelAppliedW = L.panelW; panelAppliedH = L.panelH;
        panelHasBounds = true;
        return ok;
    }

    void ReassertTopmostIfBuried(const logic::OverlayLayout& L, HWND fgRef) {
        if (!panelHwnd || !chromeHwnd || !IsWindowVisible(panelHwnd)) return;
        bool panelTm = (GetWindowLongW(panelHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        bool chromeTm = (GetWindowLongW(chromeHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        HWND checkRef = fgRef ? fgRef : GetForegroundWindow();
        HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
        bool buried = !panelTm || !chromeTm || IsWindowBuriedBelow(chromeHwnd, panelHwnd) ||
                      (checkRef && checkRef != panelHwnd && checkRef != chromeHwnd && IsWindowBuriedBelow(panelHwnd, checkRef)) ||
                      (tray && IsWindowVisible(tray) && IsWindowBuriedBelow(panelHwnd, tray));
        if (buried) EnsureOverlayTopmost(L, fgRef, false, true);
    }

    void HideOverlay(HWND msgHwnd, std::vector<AppEntry>* apps, bool asyncThumbs) {
        bool panelUp = panelHwnd && IsWindowVisible(panelHwnd);
        bool chromeUp = chromeHwnd && IsWindowVisible(chromeHwnd);
        if (!panelUp && !chromeUp && thumbs.empty()) return;
        constexpr UINT kHideFlags = SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW;
        if (panelUp || chromeUp) {
            int count = (panelUp ? 1 : 0) + (chromeUp ? 1 : 0);
            HDWP hdwp = BeginDeferWindowPos(count);
            if (hdwp && chromeUp) hdwp = DeferWindowPos(hdwp, chromeHwnd, nullptr, 0, 0, 0, 0, kHideFlags);
            if (hdwp && panelUp) hdwp = DeferWindowPos(hdwp, panelHwnd, nullptr, 0, 0, 0, 0, kHideFlags);
            if (!hdwp || !EndDeferWindowPos(hdwp)) {
                if (chromeUp) SetWindowPos(chromeHwnd, nullptr, 0, 0, 0, 0, kHideFlags);
                if (panelUp) SetWindowPos(panelHwnd, nullptr, 0, 0, 0, 0, kHideFlags);
            }
        }
        if (asyncThumbs && !thumbs.empty() && msgHwnd && IsWindow(msgHwnd)) {
            for (HTHUMBNAIL t : thumbs) {
                if (t) pendingUnregisterThumbs.push_back(t);
            }
            thumbs.clear();
            if (apps) {
                for (auto& e : *apps) e.thumb = nullptr;
            }
            PostMessageW(msgHwnd, WM_APP_UNREGISTER_THUMBS, 0, 0);
        } else {
            UnregisterThumbnails(apps);
            DrainPendingUnregisterThumbs();
        }
    }
};

inline OverlayRenderer g_renderer;

} // namespace apphopper
