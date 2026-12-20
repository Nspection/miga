#pragma once
#include "ProtocolV2.h"
#include <nlohmann/json.hpp>
#include <unordered_set>
#include <ws2tcpip.h>

namespace miga::access {
using Json=nlohmann::json;
inline bool Read(const std::string& text, Json& obj) {
    if (!text.starts_with("miga37:") || text.size()>8192) return false;
    v2::Bytes raw;
    if (!v2::Unbase64(text.substr(7),raw)) return false;
    std::unordered_set<std::string> fields;
    bool valid=true;
    obj=Json::parse(raw.begin(),raw.end(),[&](int depth, Json::parse_event_t event, Json& item) {
        if (depth>1 || (event==Json::parse_event_t::key && !fields.insert(item.get<std::string>()).second)) valid=false;
        return true;
    },false);
    return valid && obj.is_object() && obj.contains("protocol") && obj["protocol"].is_string();
}
inline bool Port(const Json& v) {return v.is_number_unsigned() && v>=1024 && v<=65535;}
inline bool Miga(const std::string& text, v2::Invitation& invitation, uint16_t& entry) {
    entry=0;
    if (!text.starts_with("miga37:")) return v2::ParseInvitation(text,invitation);
    Json obj;
    if(!Read(text,obj)||obj.size()!=3||obj["protocol"]!="miga"||!Port(obj["mirror_port"])||
       !obj["invitation"].is_string()||!v2::ParseInvitation(obj["invitation"].get<std::string>(),invitation)) return false;
    in_addr addr{};
    if (inet_pton(AF_INET,invitation.host.c_str(),&addr)!=1) return false;
    entry=obj["mirror_port"].get<uint16_t>();
    return true;
}
inline bool Awg(Json& o) {
    if ((o["protocol"]!="awg2" && o["protocol"]!="awg31") || o.size()!=8 || !o["config"].is_string() ||
        !o["pinned"].is_boolean() || !Port(o["port"]) || !o["host"].is_string() ||
        !o["activation"].is_string() || !o["id"].is_string() || !o["certificate_sha256"].is_string()) return false;
    const auto cfg=o["config"].get<std::string>(),host=o["host"].get<std::string>();
    in_addr ip{};
    if(inet_pton(AF_INET,host.c_str(),&ip)!=1 || cfg.size()>4096 || cfg.find('\0')!=std::string::npos) return false;
    const auto ep="\nEndpoint = "+host+":"+std::to_string(o["port"].get<unsigned>())+"\n";
    return cfg.find(ep)!=std::string::npos && o["id"].get<std::string>().size()==32 &&
        o["certificate_sha256"].get<std::string>().size()==64;
}
inline std::string Export(Json o) {
    o.erase("config");
    const auto s=o.dump();
    return "miga37:"+v2::Base64(reinterpret_cast<const uint8_t*>(s.data()),s.size());
}
}

