#pragma once
#include "AccessProfile.h"
#include "ClientProtocol.h"
#include "ProtocolV2Packets.h"
#include <atomic>
#include <thread>
#include <filesystem>
#include <mutex>
#include <deque>
#include <condition_variable>

namespace miga::runtime {
// Only the Windows service owns the UDP socket. No keys in arguments, logs or temporary files.
class AwgSession final : public ClientSession {
    SOCKET fd_;
    sockaddr_in peer_{};
    std::string config_,version_;
    HANDLE process_=nullptr, input_=nullptr, output_=nullptr;
    std::thread reader_,writer_;
    std::atomic<bool> stopped_{false},ready_{false};
    uint32_t local_=0, assigned_=0;
    uint16_t localPort_=0;
    std::mutex mutex_;
    std::condition_variable wake_;
    std::deque<Buffer> queue_;
    static void Close(HANDLE& h) { if(h) CloseHandle(h); h=nullptr; }
    bool Spawn() {
        wchar_t path[32768]{};
        const DWORD len=GetModuleFileNameW(nullptr,path,32768);
        if(!len||len>=32768) return false;
        const auto exe=std::filesystem::path(path).parent_path()/(version_=="awg2"?L"migaawg20.exe":L"migaawg31.exe");
        SECURITY_ATTRIBUTES sa{sizeof(sa),nullptr,TRUE};
        HANDLE in=nullptr,out=nullptr;
        auto cleanup=[&]{Close(in);Close(out);};
        if(!CreatePipe(&in,&input_,&sa,65536)||!CreatePipe(&output_,&out,&sa,65536)||
           !SetHandleInformation(input_,HANDLE_FLAG_INHERIT,0)||!SetHandleInformation(output_,HANDLE_FLAG_INHERIT,0)){
            cleanup(); return false;
        }
        STARTUPINFOEXW si{};
        si.StartupInfo.cb=sizeof(si);
        si.StartupInfo.dwFlags=STARTF_USESTDHANDLES;
        si.StartupInfo.hStdInput=in;
        si.StartupInfo.hStdOutput=out;
        SIZE_T bytes=0;
        InitializeProcThreadAttributeList(nullptr,1,0,&bytes);
        Buffer storage(bytes);
        si.lpAttributeList=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
        if(!InitializeProcThreadAttributeList(si.lpAttributeList,1,0,&bytes)){cleanup();return false;}
        HANDLE list[]={in,out};
        PROCESS_INFORMATION pi{};
        // lpApplicationName selects the pinned adjacent helper. No credentials on the command line.
        wchar_t command[]=L"migaawg --confirm-handshake";
        bool ok=UpdateProcThreadAttribute(si.lpAttributeList,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,list,sizeof(list),nullptr,nullptr) &&
            CreateProcessW(exe.c_str(),command,nullptr,nullptr,TRUE,CREATE_NO_WINDOW|EXTENDED_STARTUPINFO_PRESENT,
                           nullptr,exe.parent_path().c_str(),&si.StartupInfo,&pi);
        DeleteProcThreadAttributeList(si.lpAttributeList);
        cleanup();
        if(ok){ process_=pi.hProcess; CloseHandle(pi.hThread); }
        return ok;
    }
    bool Read(uint8_t* p,DWORD n) {
        DWORD count=0;
        while(n){
            if(!ReadFile(output_,p,n,&count,nullptr)||!count) return false;
            n-=count; p+=count;
        }
        return true;
    }
    bool Queue(uint8_t kind,const uint8_t* p,size_t n) {
        if(!n||n>8192||stopped_) return false;
        std::lock_guard lock(mutex_);
        if(queue_.size()>=512) return false;
        auto& frame=queue_.emplace_back(n+3);
        frame[0]=kind; frame[1]=uint8_t(n>>8); frame[2]=uint8_t(n);
        memcpy(frame.data()+3,p,n);
        wake_.notify_one();
        return true;
    }
    void WriteLoop() {
        while(!stopped_){
            std::unique_lock lock(mutex_);
            wake_.wait(lock,[this]{return stopped_||!queue_.empty();});
            if(stopped_) break;
            auto frame=std::move(queue_.front());queue_.pop_front();
            lock.unlock();
            DWORD n=0;
            bool ok=WriteFile(input_,frame.data(),DWORD(frame.size()),&n,nullptr)&&n==frame.size();
            SecureZeroMemory(frame.data(),frame.size());
            if(!ok)break;
        }
        stopped_=true;
    }
    void ReadLoop(){
        uint8_t h[3];
        while(!stopped_ && Read(h,3)){
            const auto n=unsigned(h[1])*256+h[2];
            if(h[0]==3 && !n){ ready_=true; continue; }
            // A legacy helper's startup notification is not proof of a handshake.
            // Authenticated inbound payload still proves connectivity on a mixed installation.
            if(!h[0]&&!n) continue;
            if(!n||n>4096) break;
            Buffer b(n);
            if(!Read(b.data(),n))break;
            if(h[0]==2){
                sendto(fd_,reinterpret_cast<const char*>(b.data()),int(n),0,reinterpret_cast<sockaddr*>(&peer_),sizeof(peer_));
            } else if(h[0]==1 && n>=20 && (b[0]>>4)==4 &&
                      v2::TranslateAddress(b.data(),b.size(),assigned_,local_,false) && onPacket){
                ready_=true;
                onPacket(std::move(b));
            }
        }
        stopped_=true;
        wake_.notify_all();
    }
public:
    AwgSession(SOCKET fd,uint32_t ip,const access::Json& o):fd_(fd),config_(o["config"].get<std::string>()),version_(o["protocol"].get<std::string>()){
        peer_.sin_family=AF_INET;peer_.sin_addr.s_addr=ip;peer_.sin_port=htons(o["port"].get<uint16_t>());
    }
    ~AwgSession() override{Stop();}
    bool Start(uint32_t local) override {
        const auto start=config_.find("\nAddress = ");
        if(start==std::string::npos||!local||stopped_||process_)return false;
        const auto ip=config_.substr(start+11,config_.find_first_of("/\r\n",start+11)-(start+11));
        in_addr addr{};
        if(inet_pton(AF_INET,ip.c_str(),&addr)!=1)return false;
        assigned_=ntohl(addr.s_addr);
        local_=local;
        sockaddr_in bound{};
        int length=sizeof(bound);
        if(getsockname(fd_,reinterpret_cast<sockaddr*>(&bound),&length))return false;
        localPort_=ntohs(bound.sin_port);
        if(!Spawn()||!Queue(0,reinterpret_cast<const uint8_t*>(config_.data()),config_.size()))return false;
        SecureZeroMemory(config_.data(),config_.size());
        writer_=std::thread([this]{WriteLoop();});
        reader_=std::thread([this]{ReadLoop();});
        return true;
    }
    void Stop() override {
        {std::lock_guard lock(mutex_); stopped_=true;}
        wake_.notify_all();
        if(process_) TerminateProcess(process_,0);
        if(writer_.joinable())writer_.join();
        if(reader_.joinable())reader_.join();
        Close(process_);Close(input_);Close(output_);
        SecureZeroMemory(config_.data(),config_.size());
        for(auto& frame:queue_)SecureZeroMemory(frame.data(),frame.size());
    }
    void SetMaximumPayload(size_t) override {}
    void RequestResume() override {}
    uint32_t Overhead() const override {return 220;}
    bool HasAddress(uint32_t ip)const override {return !stopped_ && ready_ && ip==local_;}
    bool AcceptsPort(uint16_t port)const override {return port==ntohs(peer_.sin_port);}
    bool IsControlTuple(uint32_t ip,uint16_t remote,uint16_t local,bool outbound)const override {
        return outbound && local==localPort_ && ip==ntohl(peer_.sin_addr.s_addr) && AcceptsPort(remote);
    }
    const char* Send(uint8_t* p,size_t n,uint32_t local,DatagramOutput& out,Buffer& icmp,bool& pending)override{
        if(stopped_)return "awg_stopped";
        // Allow the helper to initiate its handshake with queued VPN traffic.
        // Waiting here would deadlock profiles without an initial keepalive.
        if(n<20||(p[0]>>4)!=4||local!=local_)return "awg_address";
        out.prepare(out.context);
        auto send=[&](uint8_t* bytes,size_t size){
            return v2::TranslateAddress(bytes,size,local,assigned_,true)&&Queue(1,bytes,size);
        };
        if(n<=1280)return send(p,n)?nullptr:"awg_send_failed";
        std::vector<Buffer> fragments;
        if(!v2::FragmentInner(p,n,fragments,icmp,1280))return "awg_fragment_invalid";
        if(icmp.empty())for(auto& f:fragments)if(!send(f.data(),f.size()))return "awg_send_failed";
        return nullptr;
    }
    DecodedPacket Decode(const uint8_t* p,size_t n,uint16_t port,bool adminOnly,Buffer&,std::string&)override{
        if(!adminOnly && AcceptsPort(port))Queue(2,p,n);
        return {};
    }
    std::string Status()const override{return stopped_?"error":ready_?"ready":"connecting";}
    SessionStatus Details()const override{
        SessionStatus s;s.state=Status();s.protocol=version_;if(stopped_)s.reason="awg_unavailable";return s;
    }
};
}

