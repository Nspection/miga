#pragma once

#include "../../miga_client/include/ProtocolV3Session.h"
#include <deque>

namespace miga::transit {
using namespace v3;
using Time = Client::Time;

// One connected UDP socket, one mTLS-authorized candidate, and one V3 session.
class Responder {
public:
    Responder(const v2::Invitation& invitation, const Key& privateKey, Address local, Address peer, Time now);
    ~Responder();
    bool Expired(Time now) const;
    bool Ready(Time now) const;
    const Id& Session() const { return path_.session; }
    Bytes Receive(const Bytes& wire, Time now, Bytes& data);
    Bytes Encode(const Bytes& plain, Time now);

private:
    enum class Phase { Allocate, Channel, Hello, Bind, Probe, Commit, Ready };
    struct Exchange { Bytes request, reply; };
    struct TimedExchange { Time until; Exchange exchange; };

    Bytes StunInput(const Bytes& wire, Time now);
    Bytes Greet(const Bytes& wire);
    Bytes Record(const Bytes& wire, const Bytes& plain);
    Bytes Protect(const Bytes& plain);

    v2::Invitation invitation_;
    Key privateKey_, boot_{}, device_{}, challenge_{};
    Address local_, peer_, apparentPeer_;
    Time created_, expires_, bound_, nextChallenge_{}, nextHandshake_{};
    Phase phase_ = Phase::Allocate;
    Path path_;
    Id token_{}, receipt_{};
    Keys keys_;
    ReplayWindow replay_;
    uint32_t sent_ = 0;
    std::string username_;
    Exchange hello_, bind_, probe_, commit_;
    std::deque<TimedExchange> stunReplies_;
};

inline constexpr uint32_t LocalTag = 0xc6120001, TargetTag = 0xc6120002;
inline constexpr char Purpose[] = "miga-access/transit-v3/1";
}
