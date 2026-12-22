// The six helpers that newer MSVC runtimes have and the installed one lacks.
#include <algorithm>
#include <cstdint>
#include <cstring>
template <class T> static const void* least(const void* f, const void* l) { auto a=(const T*)f,b=(const T*)l,r=a; for (auto p=a;p!=b;++p) if (*p<*r) r=p; return r; }
template <class T> static const void* most(const void* f, const void* l) { auto a=(const T*)f,b=(const T*)l,r=a; for (auto p=a;p!=b;++p) if (*r<*p) r=p; return r; }
template <class T> static void* once(void* f, void* l) { auto a=(T*)f,b=(T*)l; if (a==b) return l; auto o=a; for (auto p=a+1;p!=b;++p) if (!(*p==*o)) *++o=*p; return o+1; }
static void turn(char* a, char* b) { while (a<b) { char t=*a; *a++=*--b; *b=t; } }
extern "C" {
void __std_rotate(void* f, void* m, void* l) noexcept { turn((char*)f,(char*)m); turn((char*)m,(char*)l); turn((char*)f,(char*)l); }
const void* __std_min_element_4u(const void* f, const void* l) noexcept { return least<uint32_t>(f,l); }
const void* __std_min_element_8u(const void* f, const void* l) noexcept { return least<uint64_t>(f,l); }
const void* __std_max_element_4u(const void* f, const void* l) noexcept { return most<uint32_t>(f,l); }
void* __std_unique_4(void* f, void* l) noexcept { return once<uint32_t>(f,l); }
void* __std_unique_8(void* f, void* l) noexcept { return once<uint64_t>(f,l); }
}

// Dawn asks Windows for system libraries in a way that needs a full path, so it is told where they are.
#include <windows.h>
#include <span>
#include <string>
#include <string_view>
#include "dawn/native/DawnNative.h"

extern "C" WGPUInstance CreateInstanceWithSystemLibraries(const WGPUInstanceDescriptor* given) {
    char folder[MAX_PATH];
    std::string system(folder, GetSystemDirectoryA(folder, MAX_PATH));
    system += '\\';
    std::string_view path = system;
    WGPUInstanceDescriptor description = given ? *given : WGPUInstanceDescriptor{};
    dawn::native::DawnInstanceDescriptor paths;
    paths.nextInChain = reinterpret_cast<wgpu::ChainedStruct*>(description.nextInChain);
    paths.additionalRuntimeSearchPaths = {&path, 1};
    description.nextInChain = reinterpret_cast<WGPUChainedStruct*>(&paths);
    return wgpuCreateInstance(&description);
}
