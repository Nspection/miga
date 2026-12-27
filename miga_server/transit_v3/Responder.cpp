#include "Responder.h"

#include <algorithm>
#include <sodium.h>

namespace miga::transit {
using namespace std::chrono;
using v2::Get16;
using v2::Put16;

namespace {
constexpr char Realm[] = "transit.miga.invalid";
constexpr auto AllocationLife = seconds{600};

template<class T> void Fill(T& value) { v2::Random(value.data(), value.size()); }
template<class T> void Append(Bytes& data, const T& value) { data.insert(data.end(), value.begin(), value.end()); }
struct WipeKey {
    Key key;
    ~WipeKey() { sodium_memzero(key.data(), key.size()); }
};
}

Responder::Responder(const v2::Invitation& invitation, const Key& privateKey, Address local, Address peer, Time now)
    : invitation_(invitation), privateKey_(privateKey), local_(local), peer_(peer), created_(now),
      expires_(now + seconds{30}), bound_(expires_) { Fill(boot_); }

Responder::~Responder() {
    sodium_memzero(privateKey_.data(), privateKey_.size());
    sodium_memzero(boot_.data(), boot_.size());
    sodium_memzero(challenge_.data(), challenge_.size());
}

bool Responder::Expired(Time now) const {
    return now >= expires_ || now >= bound_ || (phase_ != Phase::Ready && now >= created_ + seconds{30}) ||
        sent_ >= RotateAt;
}

bool Responder::Ready(Time now) const { return phase_ == Phase::Ready && !Expired(now); }

Bytes Responder::StunInput(const Bytes& wire, Time now) {
    Stun request;
    if (!ParseStun(wire, request) || request.result != Result::Request) return {};
    while (!stunReplies_.empty() && stunReplies_.front().until <= now) stunReplies_.pop_front();
    for (const auto& saved : stunReplies_) if (saved.exchange.request == wire) return saved.exchange.reply;

    const auto elapsed = duration_cast<seconds>(now - created_).count();
    const bool allocate = request.method == Method::Allocate;
    Stun response;
    response.method = request.method;
    response.transaction = request.transaction;
    const auto challenge = [&](uint16_t code, const Key* key) {
        Transaction iv{};
        Fill(iv);
        response.result = Result::Error;
        response.error = code;
        response.realm = Realm;
        response.nonce = Nonce(boot_, iv, elapsed, peer_, local_.port, true);
        return EncodeStun(response, key);
    };
    if (request.username.empty()) {
        if (!allocate || phase_ != Phase::Allocate || now < nextChallenge_) return {};
        nextChallenge_ = now + milliseconds{50};
        return challenge(401, nullptr);
    }
    if (request.realm != Realm || stunReplies_.size() >= 64) return {};
    if (allocate) {
        if (phase_ != Phase::Allocate || now < nextHandshake_ ||
            !CheckNonce(boot_, request.nonce, elapsed, peer_, local_.port)) return {};
        nextHandshake_ = now + milliseconds{50};
        Identity identity;
        if (!ReadIdentity(privateKey_, invitation_.serverKey, request, identity) ||
            identity.client != invitation_.clientId || identity.generation || identity.device == Key{} ||
            identity.purpose != ChannelPurpose(Purpose, &invitation_) || identity.attempt == Id{}) return {};
        const WipeKey integrity{IntegrityKey(invitation_.clientSecret, invitation_.serverKey, request.username, Realm)};
        if (!Authenticate(wire, integrity.key, request)) return {};
        response.result = Result::Success;
        response.relayed = local_;
        response.mapped = peer_;
        const auto reply = EncodeStun(response, &integrity.key);
        if (!AllocationContext(reply, request, integrity.key, invitation_.serverKey, invitation_.clientId,
                               path_.allocation)) return {};
        path_.attempt = identity.attempt;
        device_ = identity.device;
        username_ = request.username;
        phase_ = Phase::Channel;
        nextHandshake_ = now;
        expires_ = now + AllocationLife;
        stunReplies_.push_back({now + seconds{60}, {wire, reply}});
        return reply;
    }

    if (username_.empty() || username_ != request.username) return {};
    const WipeKey integrity{IntegrityKey(invitation_.clientSecret, invitation_.serverKey, username_, Realm)};
    if (!Authenticate(wire, integrity.key, request)) return {};
    if (!CheckNonce(boot_, request.nonce, elapsed, peer_, local_.port, false)) return challenge(438, &integrity.key);
    response.result = Result::Success;
    if (request.method == Method::ChannelBind) {
        if (phase_ == Phase::Channel) {
            path_.channel = request.channel;
            apparentPeer_ = request.peer;
            phase_ = Phase::Hello;
        } else if (phase_ != Phase::Ready || path_.channel != request.channel ||
                   apparentPeer_.ip != request.peer.ip || apparentPeer_.port != request.peer.port) return {};
        bound_ = now + AllocationLife;
    } else {
        if (phase_ != Phase::Ready || request.lifetime != AllocationLife.count()) return {};
        response.lifetime = request.lifetime;
        expires_ = now + AllocationLife;
    }
    auto reply = EncodeStun(response, &integrity.key);
    stunReplies_.push_back({now + seconds{3600}, {wire, reply}});
    return reply;
}

Bytes Responder::Greet(const Bytes& wire) {
    Greeting hello;
    NoiseHandshake noise;
    NoisePayload request;
    Bytes encoded;
    if (!ReadGreeting(invitation_, path_, Direction::ToServer, wire, nullptr, hello, &device_) ||
        hello.stage != Stage::Hello || hello.attempt != path_.attempt ||
        !noise.Start(false, invitation_.serverKey, &privateKey_) || !noise.Read(hello.noise, encoded) ||
        !ReadNoisePayload(hello.stage, encoded, request) || request.client != invitation_.clientId ||
        request.context != path_.allocation || request.attempt != path_.attempt || request.capabilities ||
        request.addresses != std::vector<std::pair<uint32_t, uint32_t>>{{LocalTag, 0}}) return {};

    auto path = path_;
    do { Fill(path.session); } while (path.session == Id{});
    path.generation = 1;
    NoisePayload answer;
    answer.session = path.session;
    answer.generation = path.generation;
    answer.attempt = path.attempt;
    answer.addresses.emplace_back(LocalTag, TargetTag);
    Fill(answer.secret);
    Fill(answer.challenge);
    Greeting reply;
    reply.stage = Stage::HelloReply;
    reply.attempt = answer.attempt;
    Key transcript{};
    encoded = EncodeNoisePayload(reply.stage, answer);
    const bool ok = !encoded.empty() && noise.Write(encoded, reply.noise) && noise.Hash(transcript);
    sodium_memzero(encoded.data(), encoded.size());
    if (!ok) return {};
    Id salt{};
    Fill(salt);
    auto out = SealGreeting(invitation_, path, reply, salt, nullptr);
    if (out.empty()) return {};
    challenge_ = answer.challenge;
    path_ = path;
    keys_ = DeriveKeys(answer.secret, transcript, invitation_.clientId, path_);
    hello_ = {wire, out};
    phase_ = Phase::Bind;
    return out;
}

Bytes Responder::Protect(const Bytes& plain) {
    Bytes out;
    if (sent_ < RotateAt)
        SealPacket(keys_.toClient, path_, Direction::ToClient, ++sent_, plain.data(), plain.size(), out);
    return out;
}

Bytes Responder::Encode(const Bytes& plain, Time now) { return Ready(now) ? Protect(plain) : Bytes{}; }

Bytes Responder::Record(const Bytes& wire, const Bytes& plain) {
    const auto control = [&](Type type, size_t n) {
        Bytes reply(plain.begin(), plain.begin() + n);
        reply[0] = uint8_t(type);
        return reply;
    };
    switch (Type(plain[0])) {
    case Type::Bind:
        if (phase_ != Phase::Bind || sodium_memcmp(plain.data() + 25, challenge_.data(), challenge_.size())) return {};
        bind_ = {wire, Protect(control(Type::Prepared, 25))};
        phase_ = Phase::Probe;
        return bind_.reply;
    case Type::Probe: {
        if (phase_ != Phase::Probe && phase_ != Phase::Ready) return {};
        auto reply = control(Type::ProbeReply, 41);
        Id receipt{};
        Fill(receipt);
        Append(reply, receipt);
        probe_ = {wire, Protect(reply)};
        if (phase_ == Phase::Probe) {
            std::copy_n(plain.data() + 25, token_.size(), token_.data());
            receipt_ = receipt;
            phase_ = Phase::Commit;
        }
        return probe_.reply;
    }
    case Type::Commit: {
        if (phase_ != Phase::Commit || sodium_memcmp(plain.data() + 25, token_.data(), token_.size()) ||
            sodium_memcmp(plain.data() + 41, receipt_.data(), receipt_.size())) return {};
        auto reply = control(Type::Committed, 25);
        Put16(reply, 0);
        commit_ = {wire, Protect(reply)};
        phase_ = Phase::Ready;
        return commit_.reply;
    }
    case Type::Status: {
        if (phase_ != Phase::Commit && phase_ != Phase::Ready) return {};
        auto reply = control(Type::StatusReply, 41);
        reply.push_back(phase_ == Phase::Ready ? 2 : 1);
        Put16(reply, 0);
        return Protect(reply);
    }
    default: return {};
    }
}

Bytes Responder::Receive(const Bytes& wire, Time now, Bytes& data) {
    data.clear();
    if (wire.size() < 4 || Expired(now)) return {};
    if (wire.size() <= MaxControl && !(wire[0] & 0xc0)) return StunInput(wire, now);
    if (!path_.channel || Get16(wire.data()) != path_.channel) return {};
    if (phase_ == Phase::Hello && wire.size() <= MaxControl) {
        if (now < nextHandshake_) return {};
        nextHandshake_ = now + milliseconds{50};
        return Greet(wire);
    }
    if (!path_.generation) return {};
    if (wire.size() <= MaxControl) {
        for (const auto* exchange : {&hello_, &bind_, &probe_, &commit_})
            if (exchange->request == wire) return exchange->reply;
    }
    Bytes plain;
    if (!OpenPacket(keys_.toServer, path_, Direction::ToServer, wire.data(), wire.size(), replay_, plain)) return {};
    if ((plain[0] >> 4) == 4) {
        if (Ready(now)) data = std::move(plain);
        return {};
    }
    return Record(wire, plain);
}
}
