// Headless GL 4.5 microbenchmark. Run as a short-lived standalone process.
#define GL_GLEXT_PROTOTYPES
#include <GL/glcorearb.h>
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <fstream>
#include <filesystem>
#include <iostream>
#include <string>
#include <vector>

static void require(bool ok, const char *message) {
    if (!ok) { std::cerr << message << '\n'; std::exit(1); }
}

static void init() {
    auto query = reinterpret_cast<PFNEGLQUERYDEVICESEXTPROC>(eglGetProcAddress("eglQueryDevicesEXT"));
    EGLDeviceEXT devices[16];
    EGLint count;
    require(query && query(16,devices,&count), "Cannot enumerate EGL devices");
    for (int i=0;i<count;i++) {
        auto display=eglGetPlatformDisplay(EGL_PLATFORM_DEVICE_EXT,devices[i],nullptr);
        if (!eglInitialize(display,nullptr,nullptr) || !eglBindAPI(EGL_OPENGL_API)) continue;
        const EGLint attributes[]={EGL_CONTEXT_MAJOR_VERSION,4,EGL_CONTEXT_MINOR_VERSION,5,EGL_NONE};
        auto ctx=eglCreateContext(display,EGL_NO_CONFIG_KHR,EGL_NO_CONTEXT,attributes);
        if (!ctx || !eglMakeCurrent(display,EGL_NO_SURFACE,EGL_NO_SURFACE,ctx)) continue;
        std::string gpu(reinterpret_cast<const char *>(glGetString(GL_RENDERER)));
        if (gpu.find("llvmpipe")!=std::string::npos || gpu.find("softpipe")!=std::string::npos) continue;
        std::cout << gpu << " GL " << glGetString(GL_VERSION) << '\n';
        return;
    }
    require(false,"No hardware EGL context");
}

static GLuint program(std::string src, int mode) {
    src.insert(src.find('\n')+1,"#define MODE "+std::to_string(mode)+"\n");
    auto s=glCreateShader(GL_COMPUTE_SHADER);
    const char *code=src.c_str();
    glShaderSource(s,1,&code,nullptr);
    glCompileShader(s);
    char log[4096]={};
    GLint status;
    glGetShaderiv(s,GL_COMPILE_STATUS,&status);
    glGetShaderInfoLog(s,sizeof(log),nullptr,log);
    require(status,log);
    auto p=glCreateProgram();
    glAttachShader(p,s);
    glLinkProgram(p);
    glGetProgramiv(p,GL_LINK_STATUS,&status);
    glGetProgramInfoLog(p,sizeof(log),nullptr,log);
    require(status,log);
    return p;
}

static void texture(int unit,int w,int h,GLenum format,GLenum layout,GLenum type,void *data) {
    GLuint id;
    glCreateTextures(GL_TEXTURE_2D,1,&id);
    glTextureStorage2D(id,1,format,w,h);
    glTextureSubImage2D(id,0,0,0,w,h,layout,type,data);
    GLint filter=unit==2?GL_NEAREST:GL_LINEAR;
    glTextureParameteri(id,GL_TEXTURE_MIN_FILTER,filter);
    glTextureParameteri(id,GL_TEXTURE_MAG_FILTER,filter);
    for (auto axis:{GL_TEXTURE_WRAP_S,GL_TEXTURE_WRAP_T})
        glTextureParameteri(id,axis,unit==1?GL_CLAMP_TO_EDGE:GL_REPEAT);
    glBindTextureUnit(unit,id);
}

struct Capture {
    uint32_t magic;
    int width,height;
    float volume[3], coverage[3], atmosphere[3], camera[30], weather[128*128*2], profile[64*2];
    uint16_t mask[128*128];
};

// A downward ray may see ground fog without crossing the cloud slab.
// Test the captured fog ceiling against the portion in front of geometry.
static bool crossesFog(const Capture &c, int eye, int pixel, float raw, std::array<float,2> planes) {
    const float *v=c.camera+15*eye;
    float u=2.f*((pixel%c.width)+.5f)/c.width-1.f;
    float w=2.f*((pixel/c.width)+.5f)/c.height-1.f;
    float a[3], b[3], d[3];
    for (int k=0;k<3;k++) {
        a[k]=v[k]-u*v[6+k];
        b[k]=v[3+k]-w*v[6+k];
    }
    for (int k=0;k<3;k++)
        d[k]=a[(k+1)%3]*b[(k+2)%3]-a[(k+2)%3]*b[(k+1)%3];
    float forward=0, squared=0;
    for (int k=0;k<3;k++) {
        squared+=d[k]*d[k];
        forward+=d[k]*v[k+6];
    }
    float depth=1.f/(raw/planes[0]+(1-raw)/planes[1]);
    float distance=std::min(c.atmosphere[1],depth*std::sqrt(squared)/std::abs(forward));
    float slope=std::copysign(1.f,forward)*d[1]/std::sqrt(squared);
    return slope<0 && v[10]+slope*distance<c.atmosphere[2];
}

int main(int argc,char **argv) {
    std::string clip=argc==4 ? argv[3] : "none";
    require((argc==3 || argc==4) && (clip=="none" || clip=="depth" || clip=="transmitting"),
            "usage: replay support.comp support.bin [none|depth|transmitting]");
    Capture c{};
    std::ifstream input(argv[2],std::ios::binary);
    input.read(reinterpret_cast<char *>(&c),sizeof(c));
    require(input && input.peek()==EOF && c.magic==0x3352434e && c.width==759 && c.height==759,
            "Expected a 759x759 High stereo support capture");
    std::ifstream shader(argv[1]);
    std::string source((std::istreambuf_iterator<char>(shader)),{});
    require(source.rfind("#version",0)==0,"Missing compute source");
    init();
    texture(0,128,128,GL_RG8,GL_RG,GL_FLOAT,c.weather);
    texture(1,64,1,GL_RG32F,GL_RG,GL_FLOAT,c.profile);
    texture(2,128,128,GL_R16UI,GL_RED_INTEGER,GL_UNSIGNED_SHORT,c.mask);
    using Pixel=std::array<uint32_t,4>;
    int pixels=c.width*c.height;
    std::array<float,2> planes{};
    std::vector<float> inputs;
    if (clip!="none") {
        inputs.resize(4*pixels);
        for (int eye=0;eye<2;eye++) {
            auto file=std::filesystem::path(argv[2]).parent_path()/("clip"+std::to_string(eye)+".bin");
            std::ifstream data(file,std::ios::binary);
            std::array<float,2> pair{};
            data.read(reinterpret_cast<char *>(pair.data()),sizeof(pair));
            data.read(reinterpret_cast<char *>(inputs.data()+eye*2*pixels),2*pixels*sizeof(float));
            require(data && data.peek()==EOF && pair[0]>0 && pair[1]>pair[0] && (!eye || pair==planes),
                    "Missing or incompatible depth and opacity pair");
            planes=pair;
        }
        texture(3,c.width,2*c.height,GL_RG32F,GL_RG,GL_FLOAT,inputs.data());
    }
    std::cout << "scene=" << clip << " near=" << planes[0] << " far=" << planes[1] << '\n';
    size_t bytes=2*pixels*sizeof(Pixel);
    GLuint output;
    glCreateBuffers(1,&output);
    glNamedBufferStorage(output,bytes,nullptr,0);
    glBindBufferBase(GL_SHADER_STORAGE_BUFFER,0,output);
    GLuint programs[4];
    for (int mode=0;mode<4;mode++) {
        GLuint p=programs[mode]=program(source,mode);
        glProgramUniform3fv(p,glGetUniformLocation(p,"camera"),10,c.camera);
        glProgramUniform3fv(p,glGetUniformLocation(p,"coverage"),1,c.coverage);
        glProgramUniform3fv(p,glGetUniformLocation(p,"atmosphere"),1,c.atmosphere);
        glProgramUniform3fv(p,glGetUniformLocation(p,"volume"),1,c.volume);
        glProgramUniform2fv(p,glGetUniformLocation(p,"planes"),1,planes.data());
        glProgramUniform1i(p,glGetUniformLocation(p,"omitOpaque"),clip=="transmitting");
        glProgramUniform2i(p,glGetUniformLocation(p,"size"),c.width,c.height);
    }
    auto dispatch=[&](int mode) {
        glUseProgram(programs[mode]);
        glDispatchCompute((c.width+7)/8,(c.height+3)/4,2);
        glMemoryBarrier(GL_SHADER_STORAGE_BARRIER_BIT|GL_BUFFER_UPDATE_BARRIER_BIT);
    };
    std::vector<Pixel> reference(2*pixels), result(2*pixels);
    bool ok=true;
    for (int m=0;m<5;m++) {
        int mode=m%4;
        glProgramUniform1i(programs[mode],glGetUniformLocation(programs[mode],"positiveControl"),m==4);
        dispatch(mode);
        glGetNamedBufferSubData(output,0,bytes,result.data());
        require(glGetError()==GL_NO_ERROR,"GPU validation failed");
        if (!m) reference=result;
        for (int e=0;e<2;e++) {
            uint64_t steps=0,hits=0,omitted=0,errors=0;
            for (int i=e*pixels;i<(e+1)*pixels;i++) {
                auto &r=result[i];
                hits+=r[1]; steps+=r[2]; omitted+=r[3];
                errors+=!std::equal(r.begin(),r.begin()+(m==3?2:3),reference[i].begin());
            }
            // Cross-check the model against stock opacity separately from
            // comparing the algorithms to each other.
            if (!m && clip=="depth" && c.atmosphere[0]<=0 && c.atmosphere[2]<=0) {
                int visible=0, unsupported=0, fog=0;
                for (int i=e*pixels;i<(e+1)*pixels;i++) {
                    if (inputs[2*i+1]<=.01f) continue;
                    if (crossesFog(c,e,i%pixels,inputs[2*i],planes)) { fog++; continue; }
                    visible++;
                    if (!reference[i][1]) unsupported++;
                }
                printf("eye=%d visible=%d unsupported=%d groundFog=%d\n",e,visible,unsupported,fog);
                ok &= visible>0 && unsupported*100<visible;
            }
            printf("mode=%d eye=%d steps=%lu nonzero=%lu omitted=%lu mismatched rays=%lu\n",m,e,steps,hits,omitted,errors);
            ok &= steps>0 && (m==4 ? errors>0 && !hits : hits>0 && !errors);
        }
    }
    glProgramUniform1i(programs[0],glGetUniformLocation(programs[0],"positiveControl"),0);
    // Force atmosphere throughout every possible sample. Trimming must
    // revert to the reference iteration count, even for upward clear rays.
    for (int mode : {2,3}) {
        auto loc=glGetUniformLocation(programs[mode],"atmosphere");
        glProgramUniform3f(programs[mode],loc,c.volume[1]+1,c.volume[0],0);
        dispatch(mode);
        glGetNamedBufferSubData(output,0,bytes,result.data());
        for (int i=0;i<2*pixels;i++)
            require(std::equal(result[i].begin(),result[i].begin()+3,reference[i].begin()),
                    "Full haze changed traversal");
        glProgramUniform3fv(programs[mode],loc,1,c.atmosphere);
    }
    printf("Full haze fallback passed. Capture haze height=%.2f end=%.2f fog top=%.2f\n",
           c.atmosphere[0],c.atmosphere[1],c.atmosphere[2]);
    constexpr int rounds=120, count=4*rounds;
    GLuint queries[count];
    glGenQueries(count,queries);
    for(int i=0;i<60;i++) dispatch(i%4);
    glFinish();
    std::vector<double> samples[4];
    const int order[]={0,1,2,3,3,2,1,0};
    for(int i=0;i<count;i++) {
        glBeginQuery(GL_TIME_ELAPSED,queries[i]);
        dispatch(order[i%8]);
        glEndQuery(GL_TIME_ELAPSED);
    }
    for(int i=0;i<count;i++) {
        GLuint64 ns=0;
        glGetQueryObjectui64v(queries[i],GL_QUERY_RESULT,&ns);
        require(ns>0 && glGetError()==GL_NO_ERROR,"Invalid GPU timing");
        samples[order[i%8]].push_back(ns/1e6);
    }
    for(int m=0;m<4;m++) {
        auto &s=samples[m];
        std::sort(s.begin(),s.end());
        printf("mode=%d stereo GPU ms n=%d median=%.4f p95=%.4f p99=%.4f\n",
            m,rounds,(s[59]+s[60])/2,s[113],s[118]);
    }
    require(ok,"Sample validation failed. Reject mismatched paths.");
}
