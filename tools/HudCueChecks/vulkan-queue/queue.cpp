// Linux-only diagnostic layer for the isolated DXVK benchmark. One timestamp
// before and after each graphics batch. No extra submits or host waits.
#include <vulkan/vk_layer.h>
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <memory>
#include <mutex>
#include <pthread.h>
#include <string>
#include <unordered_map>
#include <unistd.h>
#include <vector>

namespace {
int64_t now() {
    timespec t{};
    clock_gettime(CLOCK_MONOTONIC, &t);
    return t.tv_sec * 1000000000LL + t.tv_nsec;
}

template<class T> void* key(T handle) { return *reinterpret_cast<void**>(handle); }

struct Instance {
    VkInstance handle;
    PFN_vkGetInstanceProcAddr get;
};
struct Sample {
    int64_t enter, leave;
    uint32_t count;
};
constexpr unsigned slots = 256;

struct Device {
    VkDevice dev{};
    PFN_vkGetDeviceProcAddr get{};
    VkQueue queue{};
    VkCommandPool pool{};
    VkQueryPool timestamps{};
    std::array<VkCommandBuffer, slots*2> commands{};
    std::array<Sample, slots> samples{};
    unsigned index{};
    FILE* log{};
    FILE* pipelines{};
    PFN_vkCreateGraphicsPipelines graphics{};
    PFN_vkCreateComputePipelines compute{};
    PFN_vkGetCalibratedTimestampsKHR calibrate{};
    PFN_vkGetQueryPoolResults read{};
    PFN_vkQueueSubmit submit{};
    PFN_vkQueueSubmit2 submit2{};

    void sync() {
        VkCalibratedTimestampInfoKHR domains[2] = {
            {VK_STRUCTURE_TYPE_CALIBRATED_TIMESTAMP_INFO_KHR, nullptr, VK_TIME_DOMAIN_DEVICE_KHR},
            {VK_STRUCTURE_TYPE_CALIBRATED_TIMESTAMP_INFO_KHR, nullptr, VK_TIME_DOMAIN_CLOCK_MONOTONIC_KHR}
        };
        uint64_t values[2], uncertainty;
        if (calibrate(dev, 2, domains, values, &uncertainty) == VK_SUCCESS)
            fprintf(log, "clock,%lu,%lu,%lu,0,0\n",values[0],values[1],uncertainty);
        fflush(log);
    }
    void setup(uint32_t family, PFN_vkSetDeviceLoaderData init) {
        if (!calibrate || !init || !getenv("NOVR_QUEUE_DIR")) return;
        VkCommandPoolCreateInfo pc{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,nullptr,0,family};
        if (PFN_vkCreateCommandPool(get(dev,"vkCreateCommandPool"))(dev,&pc,nullptr,&pool)) return;
        VkQueryPoolCreateInfo qc{VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO,nullptr,0,VK_QUERY_TYPE_TIMESTAMP,slots*2,0};
        if (PFN_vkCreateQueryPool(get(dev,"vkCreateQueryPool"))(dev,&qc,nullptr,&timestamps)) return;
        VkCommandBufferAllocateInfo alloc{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,nullptr,pool,VK_COMMAND_BUFFER_LEVEL_PRIMARY,slots*2};
        if (PFN_vkAllocateCommandBuffers(get(dev,"vkAllocateCommandBuffers"))(dev,&alloc,commands.data())) return;
        for (unsigned i=0; i<commands.size(); ++i) {
            auto cmd = commands[i];
            if (init(dev, cmd)) return;
            VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,nullptr,VK_COMMAND_BUFFER_USAGE_SIMULTANEOUS_USE_BIT,nullptr};
            if (PFN_vkBeginCommandBuffer(get(dev,"vkBeginCommandBuffer"))(cmd,&begin)) return;
            if (!(i&1)) PFN_vkCmdResetQueryPool(get(dev,"vkCmdResetQueryPool"))(cmd,timestamps,i,2);
            PFN_vkCmdWriteTimestamp(get(dev,"vkCmdWriteTimestamp"))(cmd,
                (i&1) ? VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,timestamps,i);
            if (PFN_vkEndCommandBuffer(get(dev,"vkEndCommandBuffer"))(cmd)) return;
        }
        std::string path = std::string(getenv("NOVR_QUEUE_DIR"))+"/queue-"+std::to_string(getpid())+"-"+std::to_string(now())+".csv";
        log = fopen(path.c_str(),"wx");
        if (!log) return;
        fprintf(log,"type,enter,leave,top,bottom,batches\n");
        sync();
        PFN_vkGetDeviceQueue(get(dev,"vkGetDeviceQueue"))(dev,family,0,&queue);
    }
    void collect(unsigned slot) {
        auto& s = samples[slot];
        if (!s.enter) return;
        uint64_t times[2]{};
        VkResult status = read(dev,timestamps,2*slot,2,sizeof(times),times,sizeof(uint64_t),VK_QUERY_RESULT_64_BIT);
        fprintf(log,"%s,%ld,%ld,%lu,%lu,%u\n",status==VK_SUCCESS?"batch":"lost",s.enter,s.leave,times[0],times[1],s.count);
        s = {};
    }
    void close() {
        if (pipelines) fclose(pipelines);
        if (log) {
            for (unsigned i=0;i<slots;++i) collect((index+i)%slots);
            sync();
            fclose(log);
        }
        if (pool) PFN_vkDestroyCommandPool(get(dev,"vkDestroyCommandPool"))(dev,pool,nullptr);
        if (timestamps) PFN_vkDestroyQueryPool(get(dev,"vkDestroyQueryPool"))(dev,timestamps,nullptr);
    }
    template<class Info, class F> VkResult record(VkQueue q,uint32_t count,const Info* src,VkFence fence,F next) {
        if (q!=queue || !count) return next(q,count,src,fence);
        // Queue submission is externally synchronized. Only the graphics queue
        // owns the ring. Read a previous slot without waiting for completion.
        const unsigned slot=index++%slots;
        collect(slot);
        if (slot==0) sync();
        std::vector<Info> infos(src,src+count);
        std::vector<VkCommandBuffer> legacy[2];
        std::vector<VkCommandBufferSubmitInfo> modern[2];
        for (unsigned end=0;end<2;++end) {
            auto& info=infos[end?count-1:0];
            VkCommandBuffer stamp=commands[2*slot+end];
            if constexpr (std::is_same_v<Info,VkSubmitInfo>) {
                auto& v=legacy[end];
                if (info.commandBufferCount) v.assign(info.pCommandBuffers,info.pCommandBuffers+info.commandBufferCount);
                v.insert(end?v.end():v.begin(),stamp);
                info.pCommandBuffers=v.data();
                info.commandBufferCount=v.size();
            } else {
                auto& v=modern[end];
                if (info.commandBufferInfoCount) v.assign(info.pCommandBufferInfos,info.pCommandBufferInfos+info.commandBufferInfoCount);
                v.insert(end?v.end():v.begin(),{VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,nullptr,stamp,1});
                info.pCommandBufferInfos=v.data();
                info.commandBufferInfoCount=v.size();
            }
        }
        auto& sample=samples[slot];
        sample.count=count;
        sample.enter=now();
        auto status=next(q,count,infos.data(),fence);
        sample.leave=now();
        return status;
    }
};

std::mutex lock;
std::unordered_map<void*,Instance> instances;
std::unordered_map<void*,std::unique_ptr<Device>> devices;
Device& device(auto handle) {
    std::lock_guard guard(lock);
    return *devices.at(key(handle));
}
Instance instance(auto handle) {
    std::lock_guard guard(lock);
    return instances.at(key(handle));
}
template<class Info> VkResult pipeline(VkDevice dev,VkPipelineCache cache,uint32_t n,
        const Info* info,const VkAllocationCallbacks* alloc,VkPipeline* out) {
    auto& d=device(dev);
    constexpr bool graphics=std::is_same_v<Info,VkGraphicsPipelineCreateInfo>;
    auto next=[&] {
        if constexpr (graphics) return d.graphics;
        else return d.compute;
    }();
    if (!d.pipelines) return next(dev,cache,n,info,alloc,out);
    auto enter=now();
    auto status=next(dev,cache,n,info,alloc,out);
    auto leave=now();
    char thread[16]{};
    pthread_getname_np(pthread_self(),thread,sizeof(thread));
    fprintf(d.pipelines,"%s,%ld,%ld,%u,%d,%d,%s\n",graphics?"graphics":"compute",
            enter,leave,n,int(status),gettid(),thread);
    return status;
}
VkResult submit(VkQueue q,uint32_t n,const VkSubmitInfo* p,VkFence f) {
    auto& d=device(q);
    return d.record(q,n,p,f,d.submit);
}
VkResult submit2(VkQueue q,uint32_t n,const VkSubmitInfo2* p,VkFence f) {
    auto& d=device(q);
    return d.record(q,n,p,f,d.submit2);
}
void destroyDevice(VkDevice d,const VkAllocationCallbacks* alloc) {
    auto& info=device(d);
    auto destroy=PFN_vkDestroyDevice(info.get(d,"vkDestroyDevice"));
    info.close();
    { std::lock_guard guard(lock); devices.erase(key(d)); }
    destroy(d,alloc);
}
void destroyInstance(VkInstance i,const VkAllocationCallbacks* alloc) {
    auto destroy=PFN_vkDestroyInstance(instance(i).get(i,"vkDestroyInstance"));
    { std::lock_guard guard(lock); instances.erase(key(i)); }
    destroy(i,alloc);
}
template<class T> T* find(const void* chain,VkStructureType type,VkLayerFunction fn) {
    for (auto p=(T*)chain;p;p=(T*)p->pNext) if (p->sType==type && p->function==fn) return p;
    return nullptr;
}
VkResult createInstance(const VkInstanceCreateInfo* info,const VkAllocationCallbacks* alloc,VkInstance* result) {
    auto link=find<VkLayerInstanceCreateInfo>(info->pNext,VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO,VK_LAYER_LINK_INFO);
    if (!link) return VK_ERROR_INITIALIZATION_FAILED;
    auto get=link->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    link->u.pLayerInfo=link->u.pLayerInfo->pNext;
    auto status=PFN_vkCreateInstance(get(nullptr,"vkCreateInstance"))(info,alloc,result);
    if (!status) { std::lock_guard guard(lock); instances[key(*result)]={*result,get}; }
    return status;
}
VkResult createDevice(VkPhysicalDevice gpu,const VkDeviceCreateInfo* info,const VkAllocationCallbacks* alloc,VkDevice* result) {
    auto link=find<VkLayerDeviceCreateInfo>(info->pNext,VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO,VK_LAYER_LINK_INFO);
    auto init=find<VkLayerDeviceCreateInfo>(info->pNext,VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO,VK_LOADER_DATA_CALLBACK);
    if (!link) return VK_ERROR_INITIALIZATION_FAILED;
    auto inst=instance(gpu);
    auto get=link->u.pLayerInfo->pfnNextGetDeviceProcAddr;
    auto create=PFN_vkCreateDevice(link->u.pLayerInfo->pfnNextGetInstanceProcAddr(inst.handle,"vkCreateDevice"));
    link->u.pLayerInfo=link->u.pLayerInfo->pNext;
    auto status=create(gpu,info,alloc,result);
    if (status) return status;
    auto d=std::make_unique<Device>();
    d->dev=*result;
    d->get=get;
    d->graphics=PFN_vkCreateGraphicsPipelines(get(*result,"vkCreateGraphicsPipelines"));
    d->compute=PFN_vkCreateComputePipelines(get(*result,"vkCreateComputePipelines"));
    const char* trace=getenv("NOVR_PIPELINE_TRACE");
    if (trace && !strcmp(trace,"1") && getenv("NOVR_QUEUE_DIR")) {
        std::string path=std::string(getenv("NOVR_QUEUE_DIR"))+"/pipelines-"+std::to_string(getpid())+"-"+std::to_string(now())+".csv";
        d->pipelines=fopen(path.c_str(),"wx");
        if (d->pipelines) {
            setvbuf(d->pipelines,nullptr,_IOLBF,0);
            fprintf(d->pipelines,"type,enter,leave,count,result,tid,thread\n");
        }
    }
    d->read=PFN_vkGetQueryPoolResults(get(*result,"vkGetQueryPoolResults"));
    d->submit=PFN_vkQueueSubmit(get(*result,"vkQueueSubmit"));
    d->submit2=PFN_vkQueueSubmit2(get(*result,"vkQueueSubmit2"));
    if (!d->submit2) d->submit2=PFN_vkQueueSubmit2(get(*result,"vkQueueSubmit2KHR"));
    d->calibrate=PFN_vkGetCalibratedTimestampsKHR(get(*result,"vkGetCalibratedTimestampsKHR"));
    VkPhysicalDeviceProperties props;
    PFN_vkGetPhysicalDeviceProperties(inst.get(inst.handle,"vkGetPhysicalDeviceProperties"))(gpu,&props);
    auto families=PFN_vkGetPhysicalDeviceQueueFamilyProperties(inst.get(inst.handle,"vkGetPhysicalDeviceQueueFamilyProperties"));
    uint32_t n=0;
    families(gpu,&n,nullptr);
    std::vector<VkQueueFamilyProperties> queues(n);
    families(gpu,&n,queues.data());
    if (!d->pipelines && props.vendorID==0x10de && props.limits.timestampPeriod==1 && init)
        for (uint32_t i=0;i<info->queueCreateInfoCount;++i) {
            auto& family=info->pQueueCreateInfos[i];
            auto& q=queues[family.queueFamilyIndex];
            if ((q.queueFlags&VK_QUEUE_GRAPHICS_BIT) && !family.flags && q.timestampValidBits==64) {
                d->setup(family.queueFamilyIndex,init->u.pfnSetDeviceLoaderData);
                break;
            }
        }
    { std::lock_guard guard(lock); devices[key(*result)]=std::move(d); }
    return VK_SUCCESS;
}
PFN_vkVoidFunction gdpa(VkDevice d,const char* name) {
    auto next=device(d).get(d,name);
    if (!next) return nullptr;
    if (!strcmp(name,"vkDestroyDevice")) return PFN_vkVoidFunction(destroyDevice);
    if (!strcmp(name,"vkCreateGraphicsPipelines")) return PFN_vkVoidFunction(pipeline<VkGraphicsPipelineCreateInfo>);
    if (!strcmp(name,"vkCreateComputePipelines")) return PFN_vkVoidFunction(pipeline<VkComputePipelineCreateInfo>);
    if (!strcmp(name,"vkQueueSubmit")) return PFN_vkVoidFunction(submit);
    if (!strcmp(name,"vkQueueSubmit2") || !strcmp(name,"vkQueueSubmit2KHR")) return PFN_vkVoidFunction(submit2);
    return next;
}
PFN_vkVoidFunction gipa(VkInstance i,const char* name) {
    if (!strcmp(name,"vkGetInstanceProcAddr")) return PFN_vkVoidFunction(gipa);
    if (!strcmp(name,"vkGetDeviceProcAddr")) return PFN_vkVoidFunction(gdpa);
    if (!strcmp(name,"vkCreateInstance")) return PFN_vkVoidFunction(createInstance);
    if (!strcmp(name,"vkCreateDevice")) return PFN_vkVoidFunction(createDevice);
    if (!strcmp(name,"vkDestroyInstance")) return PFN_vkVoidFunction(destroyInstance);
    if (!strcmp(name,"vkDestroyDevice")) return PFN_vkVoidFunction(destroyDevice);
    if (!strcmp(name,"vkCreateGraphicsPipelines")) return PFN_vkVoidFunction(pipeline<VkGraphicsPipelineCreateInfo>);
    if (!strcmp(name,"vkCreateComputePipelines")) return PFN_vkVoidFunction(pipeline<VkComputePipelineCreateInfo>);
    if (!strcmp(name,"vkQueueSubmit")) return PFN_vkVoidFunction(submit);
    if (!strcmp(name,"vkQueueSubmit2") || !strcmp(name,"vkQueueSubmit2KHR")) return PFN_vkVoidFunction(submit2);
    return i ? instance(i).get(i,name) : nullptr;
}
}
extern "C" VKAPI_ATTR VkResult VKAPI_CALL vkNegotiateLoaderLayerInterfaceVersion(VkNegotiateLayerInterface* api) {
    api->loaderLayerInterfaceVersion=2;
    api->pfnGetInstanceProcAddr=gipa;
    api->pfnGetDeviceProcAddr=gdpa;
    api->pfnGetPhysicalDeviceProcAddr=nullptr;
    return VK_SUCCESS;
}
