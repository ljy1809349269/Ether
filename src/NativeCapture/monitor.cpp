#define NOMINMAX
#include <windows.h>
#include <dwmapi.h>
#include <d3d11.h>
#include <dxgi.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;

struct RegionReader {
    com_ptr<ID3D11Device> gpu;
    com_ptr<ID3D11DeviceContext> ctx;
    com_ptr<ID3D11Texture2D> staging;
    void init(D3D_DRIVER_TYPE driver,int w,int h) {
        check_hresult(D3D11CreateDevice(nullptr,driver,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr,0,D3D11_SDK_VERSION,gpu.put(),nullptr,ctx.put()));
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width=w; desc.Height=h; desc.MipLevels=desc.ArraySize=desc.SampleDesc.Count=1;
        desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Usage=D3D11_USAGE_STAGING; desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        check_hresult(gpu->CreateTexture2D(&desc,nullptr,staging.put()));
    }
    void copy(ID3D11Texture2D* source,UINT x,UINT y,UINT w,UINT h,BYTE* output){
        D3D11_BOX box{x,y,0,x+w,y+h,1};
        ctx->CopySubresourceRegion(staging.get(),0,0,0,0,source,0,&box);
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check_hresult(ctx->Map(staging.get(),0,D3D11_MAP_READ,0,&mapped));
        for(UINT row=0;row<h;row++)
            memcpy(output+row*w*4,static_cast<BYTE*>(mapped.pData)+row*mapped.RowPitch,w*4);
        ctx->Unmap(staging.get(),0);
    }
};
struct Capture:RegionReader {
    GraphicsCaptureItem item{nullptr};
    Direct3D11CaptureFramePool pool{nullptr};
    GraphicsCaptureSession session{nullptr};
    HWND hwnd{};
    int w{},h{};
    ~Capture(){
        try{if(session)session.Close();}catch(...){}
        try{if(pool)pool.Close();}catch(...){}
    }
    void open(HWND window,int width,int height){
        hwnd=window; w=width; h=height;
        if(!GraphicsCaptureSession::IsSupported())throw hresult_not_implemented();
        auto interop=get_activation_factory<GraphicsCaptureItem,IGraphicsCaptureItemInterop>();
        check_hresult(interop->CreateForWindow(window,guid_of<GraphicsCaptureItem>(),put_abi(item)));
        init(D3D_DRIVER_TYPE_HARDWARE,w,h);
        com_ptr<::IInspectable> inspect;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(gpu.as<IDXGIDevice>().get(),inspect.put()));
        pool=Direct3D11CaptureFramePool::CreateFreeThreaded(inspect.as<IDirect3DDevice>(),
            DirectXPixelFormat::B8G8R8A8UIntNormalized,2,item.Size());
        session=pool.CreateCaptureSession(item);
        try{session.IsCursorCaptureEnabled(false);}catch(...){}
        session.StartCapture();
    }
    int read(int sx,int sy,BYTE* output){
        auto frame=pool.TryGetNextFrame();
        if(!frame)return 0;
        if(auto next=pool.TryGetNextFrame())frame=std::move(next);
        auto size=frame.ContentSize();
        RECT r{};
        if(FAILED(DwmGetWindowAttribute(hwnd,DWMWA_EXTENDED_FRAME_BOUNDS,&r,sizeof(r))) ||
            size.Width!=r.right-r.left || size.Height!=r.bottom-r.top){
            if(!GetWindowRect(hwnd,&r) || size.Width!=r.right-r.left || size.Height!=r.bottom-r.top)return -1;
        }
        int x=sx-r.left,y=sy-r.top;
        if(x<0 || y<0 || x+w>size.Width || y+h>size.Height)return -1;
        auto access=frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        com_ptr<ID3D11Texture2D> tex;
        check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D),tex.put_void()));
        D3D11_TEXTURE2D_DESC d{};tex->GetDesc(&d);
        if(UINT(x+w)>d.Width || UINT(y+h)>d.Height)return -1;
        copy(tex.get(),x,y,w,h,output);
        return 1;
    }
};
#define EXPORT extern "C" __declspec(dllexport)
EXPORT Capture* OpenRegion(HWND hwnd,int w,int h) noexcept {
    try{
        auto c=std::make_unique<Capture>();
        c->open(hwnd,w,h);
        return c.release();
    }catch(...){return nullptr;}
}
EXPORT int ReadRegion(Capture* c,int x,int y,BYTE* output) noexcept {
    try{return c->read(x,y,output);}catch(...){return -1;}
}
EXPORT void CloseRegion(Capture* c) noexcept {delete c;}
EXPORT int CheckRegion() noexcept {
    try{
        RegionReader test;
        test.init(D3D_DRIVER_TYPE_WARP,65,19);
        UINT data[181*77];
        for(UINT i=0;i<181*77;i++)data[i]=i+23;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width=181;desc.Height=77;desc.ArraySize=desc.MipLevels=desc.SampleDesc.Count=1;
        desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
        D3D11_SUBRESOURCE_DATA init{data,181*4,0};
        com_ptr<ID3D11Texture2D> src;
        check_hresult(test.gpu->CreateTexture2D(&desc,&init,src.put()));
        UINT dest[65*19]{};
        test.copy(src.get(),73,31,65,19,reinterpret_cast<BYTE*>(dest));
        for(int i=0;i<65*19;i++)if(dest[i]!=data[(i/65+31)*181+73+i%65])return 0;
        return 1;
    }catch(...){return 0;}
}
