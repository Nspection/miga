#include "V2Transport.h"
#include "AccessProfile.h"

namespace miga::runtime {
namespace {
constexpr const ProtocolProvider* providers[] = {&v2::provider};
}

constinit const ProtocolRegistry protocols(providers);

const ProtocolProvider* ProtocolRegistry::Find(const nlohmann::json& protocol) const {
    const ProtocolProvider* selected = nullptr;
    for (const auto* provider : providers_) {
        if (!provider->accepts(protocol)) continue;
        if (selected) return nullptr;
        selected = provider;
    }
    return selected;
}

const ProtocolProvider* ProtocolRegistry::Parse(const std::string& text, ProfileInfo& result, std::string* canonical) const {
    if (text.starts_with("miga37:")) {
        access::Json o;
        if (!v2::Initialize() || !access::Read(text,o)) return nullptr;
        if (o["protocol"]=="miga") {
            v2::Invitation invite;
            uint16_t port{};
            if (!access::Miga(text,invite,port) || !v2::provider.parse(o["invitation"].get<std::string>(),result,nullptr)) return nullptr;
            result.identity+=":via:"+invite.host+":"+std::to_string(port);
            if(canonical) *canonical=text;
        } else {
            if (!access::Awg(o)) return nullptr;
            result.host=o["host"].get<std::string>();
            result.portStart=result.portEnd=o["port"].get<uint16_t>();
            result.identity=o["protocol"].get<std::string>()+":"+o["certificate_sha256"].get<std::string>()+":"+o["id"].get<std::string>();
            if(canonical) *canonical=access::Export(o);
        }
        return &v2::provider;
    }
    const ProtocolProvider* selected = nullptr;
    for (const auto* provider : providers_) {
        if (!text.starts_with(provider->prefix)) continue;
        if (selected) return nullptr;
        selected = provider;
    }
    if (!selected || !selected->parse(text, result, canonical) || result.identity.empty()) return nullptr;
    return selected;
}
}
