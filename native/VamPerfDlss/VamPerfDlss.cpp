// VamPerfDlss: native side of the DLSS module. Uses NVIDIA's NGX (DLSS SDK, NVIDIA RTX SDKs licence);
// the SDK files are linked from outside the repo (build.cmd: DLSS_SDK). Every NGX call that touches the
// immediate context runs on Unity's render thread (CommandBuffer.IssuePluginEventAndData); C# only fills per-frame data and reads status.
// This software contains source code provided by NVIDIA Corporation.
#include <d3d11.h>
#include <atomic>
#include <cstdio>
#include <cstring>
#include "nvsdk_ngx.h"
#include "nvsdk_ngx_helpers.h"
#include "nvsdk_ngx_helpers_d3d.h"
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "nvsdk_ngx_s.lib")
#pragma comment(lib, "advapi32.lib") // NGX reads its driver paths from the registry
#pragma comment(lib, "user32.lib")

static ID3D11Device* g_dev = nullptr;
static ID3D11DeviceContext* g_ctx = nullptr;
static std::atomic<int> g_events{0};

// filled by C# (main thread), read on the render thread; one slot per frame in a ring, so a slot is never rewritten while queued.
// Layout must match DlssFrame in Native.cs.
struct Frame
{
    void* color; void* output; void* depth; void* mv;   // ID3D11Resource* of Unity textures
    int renderW, renderH, outW, outH;
    float jitterX, jitterY, mvScaleX, mvScaleY;
    int reset, quality, flags, preset;                   // quality = NVSDK_NGX_PerfQuality_Value; preset = NVSDK_NGX_DLSS_Hint_Render_Preset (0 = NVIDIA's default)
    int eye, inBaseX, outBaseX;                          // VR: one feature (and history) per eye, each eye's half of the double-wide textures; desktop 0, 0, 0
};
struct InitData { const wchar_t* dllDir; const wchar_t* dataDir; int logLevel; };   // layout = Native.Start in C#

// NGX's own log (level from C#: 0 off, 1 on, 2 verbose), capped so a long session cannot fill the disk
static FILE* g_log = nullptr;
static std::atomic<int> g_logLines{0};
static void __cdecl NgxLog(const char* message, NVSDK_NGX_Logging_Level, NVSDK_NGX_Feature)
{
    if (!g_log || !message || g_logLines++ > 20000) return;
    fputs(message, g_log); size_t n = strlen(message); if (n == 0 || message[n - 1] != '\n') fputc('\n', g_log); fflush(g_log);
}

// status for C# (written on the render thread)
static std::atomic<int> g_state{0};        // 0 nothing, 1 NGX up, 2 feature live, -1 init failed, -2 DLSS not available, -3 create failed, -4 evaluate failed
static std::atomic<unsigned int> g_lastResult{0};
static std::atomic<int> g_evaluated{0};
static std::atomic<int> g_needsDriver{0};

static NVSDK_NGX_Parameter* g_params = nullptr;
struct Feat { NVSDK_NGX_Handle* h; int rw, rh, ow, oh, q, flags, preset; };
static Feat g_feat[2] = { { nullptr, 0, 0, 0, 0, -1, -1, -1 }, { nullptr, 0, 0, 0, 0, -1, -1, -1 } };

extern "C" __declspec(dllexport) int VpInit(void* unityTexture)
{
    if (g_dev) return (int)g_dev->GetFeatureLevel();
    if (!unityTexture) return -1;
    ID3D11Device* dev = nullptr;
    static_cast<ID3D11Resource*>(unityTexture)->GetDevice(&dev); // AddRefs
    if (!dev) return -2;
    dev->GetImmediateContext(&g_ctx);
    g_dev = dev;
    return (int)dev->GetFeatureLevel();
}

static void NgxInit(const InitData* d)
{
    if (g_state != 0 || !g_dev || !d) return;
    const wchar_t* paths[] = { d->dllDir };
    NVSDK_NGX_FeatureCommonInfo info = {};
    info.PathListInfo.Path = paths; info.PathListInfo.Length = 1;
    if (d->logLevel > 0)
    {
        wchar_t file[1024]; _snwprintf_s(file, _TRUNCATE, L"%s\\ngx_log.txt", d->dataDir);
        _wfopen_s(&g_log, file, L"w");
        info.LoggingInfo.LoggingCallback = &NgxLog;
        info.LoggingInfo.MinimumLoggingLevel = d->logLevel >= 2 ? NVSDK_NGX_LOGGING_LEVEL_VERBOSE : NVSDK_NGX_LOGGING_LEVEL_ON;
    }
    // our own project id (no NVIDIA application id): NVIDIA's custom-engine path
    NVSDK_NGX_Result r = NVSDK_NGX_D3D11_Init_with_ProjectID("a3f5c1d2-7b4e-4c9a-8e61-2d5f0b9c7e43", NVSDK_NGX_ENGINE_TYPE_CUSTOM, "VaM-1.22",
        d->dataDir, g_dev, &info, NVSDK_NGX_Version_API);
    g_lastResult = (unsigned int)r;
    if (NVSDK_NGX_FAILED(r)) { g_state = -1; return; }
    r = NVSDK_NGX_D3D11_GetCapabilityParameters(&g_params);
    g_lastResult = (unsigned int)r;
    int avail = 0, needs = 0;
    if (NVSDK_NGX_SUCCEED(r))
    {
        NVSDK_NGX_Parameter_GetI(g_params, NVSDK_NGX_Parameter_SuperSampling_Available, &avail);
        NVSDK_NGX_Parameter_GetI(g_params, NVSDK_NGX_Parameter_SuperSampling_NeedsUpdatedDriver, &needs);
    }
    g_needsDriver = needs;
    g_state = (NVSDK_NGX_SUCCEED(r) && avail) ? 1 : -2;
}

static void ReleaseFeature()
{
    for (auto& f : g_feat) { if (f.h) { NVSDK_NGX_D3D11_ReleaseFeature(f.h); f.h = nullptr; } f.q = -1; }
}

// GPU time of the NGX evaluate: D3D11 timestamp queries around it, a ring read a few frames later without stalling (render thread only)
struct GpuQ { ID3D11Query* dis; ID3D11Query* t0; ID3D11Query* t1; bool used; };
static GpuQ g_q[8] = {};
static int g_qNext = 0;
static std::atomic<long long> g_gpuSumUs{0};
static std::atomic<int> g_gpuCount{0};

static bool QueryReady(GpuQ& q)
{
    if (!q.dis) {
        D3D11_QUERY_DESC d = {}; d.Query = D3D11_QUERY_TIMESTAMP_DISJOINT;
        if (FAILED(g_dev->CreateQuery(&d, &q.dis))) return false;
        d.Query = D3D11_QUERY_TIMESTAMP;
        if (FAILED(g_dev->CreateQuery(&d, &q.t0)) || FAILED(g_dev->CreateQuery(&d, &q.t1)))
        {   // a half-made slot would pass the !q.dis test next time and End() a null query
            if (q.t0) q.t0->Release(); if (q.t1) q.t1->Release(); q.dis->Release(); q.dis = q.t0 = q.t1 = nullptr; return false;
        }
    }
    if (!q.used) return true;
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj; UINT64 a, b;
    if (g_ctx->GetData(q.dis, &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;   // not done yet: skip timing this frame
    if (g_ctx->GetData(q.t0, &a, sizeof(a), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK || g_ctx->GetData(q.t1, &b, sizeof(b), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
    if (!dj.Disjoint && dj.Frequency > 0 && b > a) { g_gpuSumUs += (long long)((b - a) * 1000000ull / dj.Frequency); g_gpuCount++; }
    q.used = false;
    return true;
}

static void ReleaseQueries() { for (auto& q : g_q) { if (q.dis) q.dis->Release(); if (q.t0) q.t0->Release(); if (q.t1) q.t1->Release(); q = GpuQ{}; } }

static void Evaluate(const Frame* f)
{
    if (g_state < 1 || !f || !f->color || !f->output || f->eye < 0 || f->eye > 1) return;
    Feat& ft = g_feat[f->eye];
    if (!ft.h || f->renderW != ft.rw || f->renderH != ft.rh || f->outW != ft.ow || f->outH != ft.oh || f->quality != ft.q || f->flags != ft.flags || f->preset != ft.preset)
    {
        if (ft.h) { NVSDK_NGX_D3D11_ReleaseFeature(ft.h); ft.h = nullptr; }
        NVSDK_NGX_DLSS_Create_Params cp = {};
        cp.Feature.InWidth = f->renderW; cp.Feature.InHeight = f->renderH;
        cp.Feature.InTargetWidth = f->outW; cp.Feature.InTargetHeight = f->outH;
        cp.Feature.InPerfQualityValue = (NVSDK_NGX_PerfQuality_Value)f->quality;
        cp.InFeatureCreateFlags = f->flags;
        // the model (DLSS 4.5 transformer M / L, transformer K, CNN E) is chosen per quality mode before create; NGX reads the hint of the mode in use
        const char* hints[] = { NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_DLAA, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Quality, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Balanced,
                                NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Performance, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraPerformance, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraQuality };
        for (const char* h : hints) NVSDK_NGX_Parameter_SetUI(g_params, h, (unsigned int)f->preset);
        NVSDK_NGX_Result r = NGX_D3D11_CREATE_DLSS_EXT(g_ctx, &ft.h, g_params, &cp);
        g_lastResult = (unsigned int)r;
        if (NVSDK_NGX_FAILED(r)) { ft.h = nullptr; g_state = -3; return; }
        ft.rw = f->renderW; ft.rh = f->renderH; ft.ow = f->outW; ft.oh = f->outH; ft.q = f->quality; ft.flags = f->flags; ft.preset = f->preset;
        g_state = 2;
    }
    NVSDK_NGX_D3D11_DLSS_Eval_Params ep = {};
    ep.Feature.pInColor = (ID3D11Resource*)f->color;
    ep.Feature.pInOutput = (ID3D11Resource*)f->output;
    ep.pInDepth = (ID3D11Resource*)f->depth;
    ep.pInMotionVectors = (ID3D11Resource*)f->mv;
    ep.InJitterOffsetX = f->jitterX; ep.InJitterOffsetY = f->jitterY;
    ep.InMVScaleX = f->mvScaleX; ep.InMVScaleY = f->mvScaleY;
    ep.InReset = f->reset;
    ep.InRenderSubrectDimensions.Width = f->renderW; ep.InRenderSubrectDimensions.Height = f->renderH;
    ep.InColorSubrectBase.X = f->inBaseX; ep.InDepthSubrectBase.X = f->inBaseX; ep.InMVSubrectBase.X = f->inBaseX; ep.InOutputSubrectBase.X = f->outBaseX;
    GpuQ& q = g_q[g_qNext]; bool timed = QueryReady(q);
    if (timed) { g_ctx->Begin(q.dis); g_ctx->End(q.t0); }
    NVSDK_NGX_Result r = NGX_D3D11_EVALUATE_DLSS_EXT(g_ctx, ft.h, g_params, &ep);
    if (timed) { g_ctx->End(q.t1); g_ctx->End(q.dis); q.used = true; g_qNext = (g_qNext + 1) % 8; }
    g_lastResult = (unsigned int)r;
    if (NVSDK_NGX_FAILED(r)) { g_state = -4; return; }
    g_evaluated++;
}

static void Shutdown()
{
    ReleaseFeature();
    ReleaseQueries();
    if (g_params) { NVSDK_NGX_D3D11_DestroyParameters(g_params); g_params = nullptr; }
    if (g_state != 0 && g_state != -1 && g_dev) NVSDK_NGX_D3D11_Shutdown1(g_dev);
    g_state = 0;
}

static void __stdcall OnRenderEvent(int eventId, void* data)
{
    // Unity's render thread: the only place the immediate context may be used
    if (!g_ctx) return;
    g_events++;
    switch (eventId)
    {
        case 10: NgxInit((const InitData*)data); break;
        case 11: Evaluate((const Frame*)data); break;
        case 12: ReleaseFeature(); if (g_state == 2) g_state = 1; break;
        case 13: Shutdown(); break;
    }
}

extern "C" __declspec(dllexport) void* VpEventFunc() { return (void*)&OnRenderEvent; }
extern "C" __declspec(dllexport) int VpEvents() { return g_events; }
extern "C" __declspec(dllexport) int VpState() { return g_state; }
extern "C" __declspec(dllexport) unsigned int VpLastResult() { return g_lastResult; }
extern "C" __declspec(dllexport) int VpEvaluated() { return g_evaluated; }
extern "C" __declspec(dllexport) int VpNeedsDriver() { return g_needsDriver; }

// at exit, after the render thread has run event 13 (or when NGX never came up)
extern "C" __declspec(dllexport) void VpShutdown()
{
    if (g_ctx) { g_ctx->Release(); g_ctx = nullptr; }
    if (g_dev) { g_dev->Release(); g_dev = nullptr; }
}

// mean GPU ms of the DLSS evaluate since the last call (C#, main thread; -1 = no sample yet)
extern "C" __declspec(dllexport) float VpGpuMs()
{
    int n = g_gpuCount.exchange(0); long long us = g_gpuSumUs.exchange(0);
    return n > 0 ? (float)(us / 1000.0 / n) : -1.0f;
}
