// Local unit test against the real dispatch function with a synchronous, deterministic sink.
// Does not load the engine or read user files.
#include "../spine_poc/Sts2SpinePtrcallPoc.cpp"
#include <cassert>
#include <cstdio>
#include <array>
#include <random>
#include <thread>
#include <vector>
#include <utility>

static char attr_b, vertex_b, clear_b, free_b, raw_b, remove_b, server, other;
struct Pack { int64_t size; const unsigned char* data; };
static_assert(sizeof(Pack)==sizeof(PackedStorage));
static uint64_t forwarded, received;
static std::vector<uint8_t> drawn[2];
static bool nest=false;
static void size_of(void* data, const void* const*, void* result,int) {
    *static_cast<int64_t*>(result)=static_cast<const Pack*>(data)->size;
}
static const uint8_t* bytes_of(const void* p, int64_t i) {
    return static_cast<const Pack*>(p)->data ? static_cast<const Pack*>(p)->data+i : nullptr;
}
static void sink(const void* method,void* instance,const void* const* args,void*) {
    forwarded++;
    if(nest) {
        nest=false;
        ptrcall_dispatch(&clear_b,&server,args,nullptr);
    }
    if(!args || !args[3] || instance!=&server || (method!=&attr_b && method!=&vertex_b)) return;
    auto* p=static_cast<const Pack*>(args[3]);
    if(!p->data || p->size<1 || p->size>1536) return;
    drawn[method==&attr_b].assign(p->data,p->data+p->size);
}
static uint64_t step(const void* bind,uint64_t rid,Pack& bytes,int64_t surface=0,int64_t offset=0,void* instance=&server,void* ret=nullptr) {
    auto before=forwarded;
    const void* args[]={&rid,&surface,&offset,&bytes};
    received++;
    ptrcall_dispatch(bind,instance,args,ret);
    return forwarded-before;
}
int main(){
    assert(SetEnvironmentVariableW(L"STS2_SPINE_ATTRIBUTE_DEDUP", L"0") && !attr::requested());
    assert(SetEnvironmentVariableW(L"STS2_SPINE_ATTRIBUTE_DEDUP", L"1") && attr::requested());
    assert(SetEnvironmentVariableW(L"STS2_SPINE_ATTRIBUTE_DEDUP", nullptr) && attr::requested());
    g_tls_index=TlsAlloc(); assert(g_tls_index!=TLS_OUT_OF_INDEXES);
    g_rs_singleton=&server; g_orig_ptrcall=sink; g_mb_free_rid=&free_b;
    attr::update=&attr_b; attr::remove_surface=&remove_b; attr::raw_add=&raw_b; attr::clear_mesh=&clear_b;
    attr::read_bytes=bytes_of;
    g_pba_size=size_of;
    __atomic_store_n(&g_bypass_active, 1, __ATOMIC_RELEASE);
    attr::activate(); assert(attr::owner);
    uint64_t rid=0x222200001177ULL;
    std::array<uint8_t,1536> values{};
    Pack data{48,values.data()};
    auto track=[&](int64_t n=4){attr::history.attach(rid,attr::epoch(),n);};
    auto write=[&](){return step(&attr_b,rid,data);};
    assert(write()==1 && write()==1);
    track();
    assert(write()==1 && write()==0);
    for(int i=0;i<48;i++){
        values[i]^=0xff;
        assert(write()==1 && write()==0 && drawn[1][i]==values[i]);
    }
    Pack pos{32,values.data()};
    assert(step(&vertex_b,rid,pos)==1 && step(&vertex_b,rid,pos)==1 && write()==0);
    assert(step(&attr_b,rid,data,0,0,&other)==1);
    assert(step(&attr_b,rid,data,0,0,&server,&other)==1 && write()==1);
    track(); assert(write()==1 && write()==0);
    assert(step(&attr_b,rid,data,0,1)==1 && write()==1);
    track(); assert(write()==1 && step(&attr_b,rid,data,1)==1 && write()==1);
    for (const void* bind:{&free_b,&remove_b,&clear_b,&raw_b}) {
       track(); assert(write()==1 && write()==0);
       assert(step(bind,rid,data)==1 && write()==1 && write()==1);
    }
    track(); assert(write()==1 && write()==0);
    auto alias=rid+(1ULL<<32);
    assert(step(&attr_b,alias,data)==1);
    attr::history.attach(alias,attr::epoch(),4);assert(write()==1 && write()==1);
    for (int bad: {0,-1,129,999999}) {track(bad);assert(write()==1 && write()==1);}
    for(int n:{0,-1,47,49,10000000}){
        track();assert(write()==1);
        Pack broken{n,values.data()};
        assert(step(&attr_b,rid,broken)==1 && write()==1);
    }
    Pack broken{48,nullptr};track();assert(write()==1 && step(&attr_b,rid,broken)==1 && write()==1);
    track(); assert(write()==1 && write()==0);
    uint64_t a,b,c;
    assert(sts2_spine_poc_attribute_counts(&a,&b,&c)==1 && a>=b && b>=c && c>0);
    std::thread worker([&](){assert(sts2_spine_poc_attribute_counts(&a,&b,&c)==0);assert(write()==1);});worker.join();
    assert(write()==1 && write()==1);
    track();nest=true;assert(write()==2 && write()==1);
    assert(!attr::owner->in_dispatch && !attr::owner->last_was_add);
    track(); assert(write()==1 && write()==0);
    attr::owner->last_was_add=1;
    assert(write()==0 && !attr::owner->last_was_add);
    auto* last=attr::owner;
    attr::owner=nullptr;
    assert(write()==1 && write()==1);
    attr::owner=last;attr::revoke();
    std::mt19937 prng(53961);
    for (int n=1;n<=128;++n) {
        track(n);
        std::vector<uint8_t> input[2]={std::vector<uint8_t>(8*n),std::vector<uint8_t>(12*n)};
        for (int i=0;i<12000;++i){
            int a=prng() & 1;
            auto& v=input[a];
            if(prng()%7==0)v[prng()%v.size()]=uint8_t(prng());
            if(prng()%503==0)track(n);
            if(prng()%1051==0)attr::revoke();
            Pack p{int64_t(v.size()),v.data()};
            auto before=forwarded;
            step(a?&attr_b:&vertex_b,rid,p);
            assert(a || before+1==forwarded);
            assert(drawn[a]==v);
        }
    }
    track();
    assert(write()==1 && write()==0);
    on_deinitialize(nullptr, GDEXTENSION_INITIALIZATION_SCENE);
    assert(write()==1 && write()==1 && !__atomic_load_n(&g_bypass_active,__ATOMIC_ACQUIRE));
    assert(received+1==attr::avoided+forwarded); // one nested clear in the sink
    std::printf("PASS real dispatch. transitions=%llu, forwarded=%llu, avoided=%llu, epoch=%llu, bytes=%zu\n",
        (unsigned long long)received,(unsigned long long)forwarded,
        (unsigned long long)attr::avoided,(unsigned long long)attr::epoch(),sizeof(attr::history));
    TlsFree(g_tls_index);
}
