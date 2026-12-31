#include "runtime/FlowTable.h"

#include <algorithm>

namespace miga::runtime {
namespace {
constexpr auto udpIdleTimeout = std::chrono::minutes(20);
}
FlowTable::FlowTable(SocketDirectory& sockets) : sockets_(sockets) { flows_.reserve(65536); }

void FlowTable::SetProbeHandler(ProbeHandler handler) { probe_ = std::move(handler); }

void FlowTable::RecheckRoutes(const KeepRoute& keep) {
    for (auto& [key, flow] : flows_) {
        if (key.proto == 17 || flow.route.kind != FlowRoute::Kind::Unavailable)
            flow.recheck = !keep || !keep(key, flow.route, flow.owner, flow.evidence);
    }
}

bool FlowTable::StillRouted(const Packet& packet, const FlowRoute& route, Clock::time_point now) {
    const auto current = Lookup(packet.view, packet.address.Timestamp, now);
    return current.action == Action::Send && current.route.kind == route.kind &&
        current.route.serverId == route.serverId && current.route.translatedIp == route.translatedIp;
}

std::optional<FlowRoute> FlowTable::RouteToRecheck(const FlowKey& key) const {
    auto it = flows_.find(key);
    if (it == flows_.end() || !it->second.recheck) return {};
    return it->second.route;
}

void FlowTable::Seed(const SocketTuple& tuple, int64_t timestamp, Clock::time_point now, bool verifyIpv4) {
    PacketView packet; packet.tuple = tuple;
    RouteDecision decision; decision.owner = sockets_.Find(tuple, timestamp, false, now);
    if (Commit(packet, timestamp, decision, now)) {
        auto& flow = flows_.at(FlowKey::From(tuple));
        flow.seeded = true;
        // Existing IPv6 sockets still need a policy decision before any packet is sent.
        flow.recheck = tuple.ipv6 || verifyIpv4;
    }
}

bool FlowTable::SyntheticDirectHandshake::SameInterface(const PacketContext& address) const {
    return path.interfaceIndex == address.Network.IfIdx && subInterface == address.Network.SubIfIdx;
}

void FlowTable::TrackSyntheticDirectSyn(const PacketView& packet, const PacketContext& address,
    const TunnelRouteCache::SyntheticDirectPath& path, uint64_t policyEpoch) {
    const auto found = flows_.find(FlowKey::From(packet.tuple));
    if (found == flows_.end()) return;
    auto& flow = found->second;
    if (flow.syntheticDirect || !flow.syn || *flow.syn != packet.tcp.sequence || !flow.evidence.synthetic ||
        flow.route.kind != FlowRoute::Kind::Direct || !flow.route.translatedIp || !flow.owner ||
        path.path.interfaceIndex != address.Network.IfIdx) return;
    flow.syntheticDirect = SyntheticDirectHandshake{path.path, path.revision, policyEpoch, address.Network.SubIfIdx};
}

FlowTable::SyntheticDirectSend FlowTable::PrepareSyntheticDirectSend(const SocketTuple& tuple,
    const PacketView& packet, const PacketContext& address, const FinPayload& payload, uint64_t deferredGeneration, bool pinned,
    std::optional<SyntheticDirectDelivery>& delivery) {
    SyntheticDirectSend send;
    const auto& tcp = packet.tcp;
    const bool incoming = !address.Outbound;
    const bool handshake = (tcp.flags & 0x17) == (incoming ? 0x12 : 0x10);
    if (!deferredGeneration && !handshake && !(tcp.flags & 1)) return send;
    const auto key = FlowKey::From(tuple);
    const auto found = flows_.find(key);
    if (found == flows_.end()) return send;
    auto& flow = found->second;
    if (!flow.syntheticDirect || !flow.syn || flow.route.kind != FlowRoute::Kind::Direct || !flow.route.translatedIp ||
        (incoming && flow.route.translatedIp != packet.tuple.localIp) ||
        (deferredGeneration && deferredGeneration != flow.id)) return send;
    send.flow = &flow;
    auto& proof = *flow.syntheticDirect;
    if (!proof.established || flow.reset || !proof.SameInterface(address)) return send;

    if (incoming && (tcp.flags & 4)) {
        // A queued reset has not reached the local socket yet.
        send.deferredPeerReset = true;
        delivery.emplace(SyntheticDirectDelivery{key, flow.id, {}, {}, true, false});
        delivery->peerReset = true;
        ++flow.peerResetsInFlight;
        return send;
    }

    const bool fin = (tcp.flags & 1) != 0;
    const auto clientFinAckThrough = incoming ? ClientFinAckThrough(flow, tcp) : 0;
    // A peer FIN needs both a successful injection and a matching local ACK.
    if (incoming && fin && !proof.peerFinEnd) {
        send.pendingPeerFin = true;
        delivery.emplace(SyntheticDirectDelivery{key, flow.id, {}, {}, true, false});
        const auto id = ++nextFinSendId_;
        if (pinned && tcp.sequence == *proof.peerNext)
            delivery->peerFinInjection = SyntheticDirectDelivery::PeerFinInjection{tcp.sequence, id};
        Fin candidate{tcp};
        if (!tcp.payloadLength || (payload.bytes.size() == tcp.payloadLength &&
            payload.hash && payload.hash(payload.bytes, candidate.digest))) {
            const auto end = candidate.End();
            // SendObserved may invoke its callback before returning.
            if (pendingPeerFins_[flow.id].Register(std::move(candidate), id, clientFinAckThrough)) {
                delivery->peerFinSend = SyntheticDirectDelivery::PeerFinSend{end, id};
            } else {
                ++proof.peerFinOverflowInFlight;
                delivery->peerFinSend = SyntheticDirectDelivery::PeerFinSend{end, 0};
            }
        }
        return send;
    }
    uint64_t peerFinAckThrough = 0;
    if (!incoming && !proof.peerFinEnd && (tcp.flags & 0x16) == 0x10) {
        const auto pending = pendingPeerFins_.find(flow.id);
        const auto advance = tcp.acknowledgment - *proof.peerNext;
        if (pending != pendingPeerFins_.end() && advance < 0x80000000u) {
            if (auto* endpoint = pending->second.Find(tcp.acknowledgment)) {
                if (advance && !endpoint->localAck) {
                    endpoint->localAck = PeerFinEndpoint::LocalAck{tuple, address.Timestamp, nextFinSendId_,
                        !proof.clientFinAfterPeerFin.has_value()};
                }
                if (endpoint->localAck) {
                    peerFinAckThrough = endpoint->localAck->through;
                    if (ConfirmPeerFin(flow, *endpoint)) {
                        if (endpoint->inFlight.empty()) pendingPeerFins_.erase(pending);
                        else std::erase_if(pending->second.endpoints, [&](const PeerFinEndpoint& entry) {
                            return entry.end != tcp.acknowledgment;
                        });
                    }
                }
            }
        }
    }
    const bool acknowledges = incoming ? clientFinAckThrough != 0 :
        (tcp.flags & 0x16) == 0x10 && proof.peerFinEnd == tcp.acknowledgment;
    const bool firstClientFinObserved = !incoming && fin && !proof.clientFinAfterPeerFin.has_value();
    if (!incoming) {
        // The captured local ACK proves receipt even if forwarding it fails.
        if (acknowledges) {
            proof.peerFinObservedByClient = true;
            if (tcp.acknowledgment - *proof.peerNext < 0x80000000u) proof.peerNext = tcp.acknowledgment;
        }
        if (firstClientFinObserved)
            proof.clientFinAfterPeerFin = proof.peerFinObservedByClient;
    }
    const bool firstClientFin = !incoming && fin && !proof.clientFinEnd;
    if (!acknowledges && !peerFinAckThrough && !firstClientFin) return send;
    const auto& sentEnd = incoming ? proof.peerFinEnd : proof.clientFinEnd;
    const bool pureAck = (tcp.flags & 0x3f) == 0x10 && !tcp.payloadLength;
    const bool finalAck = pureAck && sentEnd == tcp.sequence;
    delivery.emplace(SyntheticDirectDelivery{key, flow.id, {}, {}, incoming, finalAck});
    if (acknowledges || peerFinAckThrough) delivery->acknowledgedEnd = tcp.acknowledgment;
    delivery->peerFinAckThrough = peerFinAckThrough;
    delivery->clientFinAckThrough = clientFinAckThrough;
    if (firstClientFin) {
        const auto id = ++nextFinSendId_;
        auto& attempt = delivery->clientFinSend.emplace(SyntheticDirectDelivery::ClientFinSend{tcp, id});
        Fin candidate{tcp};
        pendingClientFins_[flow.id][candidate.End()].inFlight.push_back(id);
        if (!tcp.payloadLength || (payload.bytes.size() == tcp.payloadLength &&
            payload.hash && payload.hash(payload.bytes, candidate.digest))) {
            attempt.digest = candidate.digest;
            // Keep the original bytes eligible for an exact retry even if submission fails.
            if (firstClientFinObserved) clientFins_.emplace(flow.id, std::move(candidate));
        }
        ++proof.clientFinsInFlight;
    }
    if (incoming && pureAck && !sentEnd) {
        const auto pending = pendingPeerFins_.find(flow.id);
        if (pending != pendingPeerFins_.end()) {
            const auto* endpoint = pending->second.Find(tcp.sequence);
            if (endpoint && endpoint->localAck) delivery->pendingPeerFinalAckSequence = tcp.sequence;
        }
    }
    return send;
}

bool FlowTable::ConfirmPeerFin(Flow& flow, const PeerFinEndpoint& endpoint) {
    const auto& ack = endpoint.localAck;
    auto& proof = *flow.syntheticDirect;
    if (!ack || !endpoint.firstSuccessfulSend || endpoint.firstSuccessfulSend > ack->through ||
        endpoint.end - *proof.peerNext >= 0x80000000u ||
        flow.reset || flow.recheck || flow.policyRejected || !proof.established) return false;

    proof.peerFinEnd = endpoint.end;
    proof.peerFinConfirmedSend = endpoint.firstSuccessfulSend;
    proof.peerFinObservedByClient = true;
    proof.peerNext = endpoint.end;
    if (ack->beforeClientFin && proof.clientFinAfterPeerFin.has_value()) proof.clientFinAfterPeerFin = true;
    Touch(flow, ack->tuple, ack->timestamp, Clock::now(), &endpoint.injected->fin.packet, true);

    proof.peerFinAcknowledged |= ack->deliveredThrough >= endpoint.firstSuccessfulSend;
    proof.peerFinPayloadAcknowledged |= ack->finalDeliveredThrough >= endpoint.firstSuccessfulSend;
    for (const auto& [end, through] : ack->deliveredPeerFinalAcks)
        RecordClientFinAck(flow, end, through, true);
    UpdateConfirmedPeerFin(flow, endpoint);
    return true;
}

void FlowTable::UpdateConfirmedPeerFin(Flow& flow, const PeerFinEndpoint& endpoint) {
    auto& proof = *flow.syntheticDirect;
    const auto candidate = endpoint.Candidate();
    // Progress and delivery of ACKs survive while the exact retry is undecided.
    // Unfinished variants can veto a retry, but only successful ones can leave
    // permanent ambiguity or prove that the peer FIN preceded the client FIN.
    proof.peerFinAmbiguous = candidate.ambiguous;
    proof.peerFinConfirmedSend = endpoint.firstSuccessfulSend;
    proof.peerFinFirstPossibleSend = candidate.firstSend;
    if (candidate.ambiguous) return;

    peerFins_.try_emplace(flow.id, candidate.fin);
    RecordClientFinAck(flow, endpoint.injected->fin.packet.acknowledgment, endpoint.injected->clientFinAckThrough, false);
}

uint64_t FlowTable::ClientFinAckThrough(const Flow& flow, const TcpPacketState& packet) const {
    return (packet.flags & 0x16) == 0x10 && IsClientFinEndpoint(flow, packet.acknowledgment)
        ? nextFinSendId_ : 0;
}

bool FlowTable::IsClientFinEndpoint(const Flow& flow, uint32_t end) const {
    const auto& proof = *flow.syntheticDirect;
    if (proof.clientFinEnd) return proof.clientFinEnd == end;
    const auto pending = pendingClientFins_.find(flow.id);
    return pending != pendingClientFins_.end() && pending->second.contains(end);
}

void FlowTable::RecordClientFinAck(Flow& flow, uint32_t end, uint64_t through, bool finalAck) {
    if (!through || flow.reset || flow.recheck || flow.policyRejected) return;
    auto& proof = *flow.syntheticDirect;
    // The ACK can complete on either side of the FIN's completion. Its
    // capture only covers attempts that were already submitted at that point.
    if (proof.clientFinEnd == end && proof.clientFinConfirmedSend <= through) {
        proof.clientFinAcknowledged = true;
        proof.clientFinPayloadAcknowledged |= finalAck;
    }
    if (const auto pending = pendingClientFins_.find(flow.id); pending != pendingClientFins_.end()) {
        if (const auto endpoint = pending->second.find(end); endpoint != pending->second.end()) {
            auto& state = endpoint->second;
            state.acknowledgedThrough = (std::max)(state.acknowledgedThrough, through);
            if (finalAck) state.finalAcknowledgedThrough = (std::max)(state.finalAcknowledgedThrough, through);
        }
    }
}

bool FlowTable::HasPendingPeerFin(const SocketTuple& tuple) const {
    if (pendingPeerFins_.empty()) return false;
    const auto found = flows_.find(FlowKey::From(tuple));
    return found != flows_.end() && pendingPeerFins_.contains(found->second.id);
}

bool FlowTable::HasPendingClientFin(const SocketTuple& tuple) const {
    const auto found = flows_.find(FlowKey::From(tuple));
    return found != flows_.end() && found->second.syntheticDirect &&
        found->second.syntheticDirect->clientFinsInFlight;
}

bool FlowTable::HasPendingPeerReset(const SocketTuple& tuple) const {
    const auto found = flows_.find(FlowKey::From(tuple));
    return found != flows_.end() && found->second.peerResetsInFlight;
}

void FlowTable::CompleteSyntheticDirectDelivery(const SyntheticDirectDelivery& delivery, bool success) {
    const auto found = flows_.find(delivery.key);
    if (found == flows_.end()) return;
    auto& flow = found->second;
    if (flow.id != delivery.generation) return;
    if (delivery.peerReset) {
        --flow.peerResetsInFlight;
        if (success && !flow.reset) {
            flow.reset = true;
            flow.lastSeen = Clock::now();
            deadlines_.Set(delivery.key, Due(flow, delivery.key.proto));
        }
        return;
    }
    if (!flow.syntheticDirect) return;
    auto& proof = *flow.syntheticDirect;
    if (const auto& send = delivery.peerFinSend; send) {
        if (!send->id) {
            --proof.peerFinOverflowInFlight;
            proof.pendingPeerFinOverflow |= success;
        } else if (const auto pending = pendingPeerFins_.find(flow.id); pending != pendingPeerFins_.end()) {
            auto& endpoints = pending->second.endpoints;
            const auto endpoint = std::find_if(endpoints.begin(), endpoints.end(), [&](const PeerFinEndpoint& entry) {
                return entry.end == send->end;
            });
            if (endpoint != endpoints.end() && endpoint->Complete(send->id, success)) {
                const bool confirmed = proof.peerFinEnd == endpoint->end;
                if (confirmed) UpdateConfirmedPeerFin(flow, *endpoint);
                if (confirmed || (success && ConfirmPeerFin(flow, *endpoint))) {
                    if (endpoint->inFlight.empty()) pendingPeerFins_.erase(pending);
                    else std::erase_if(endpoints, [&](const PeerFinEndpoint& entry) { return entry.end != send->end; });
                } else {
                    if (!endpoint->injected && endpoint->inFlight.empty()) endpoints.erase(endpoint);
                    if (endpoints.empty()) pendingPeerFins_.erase(pending);
                }
            }
        }
    }
    const bool delivered = success && !flow.reset && !flow.recheck && !flow.policyRejected && proof.established;
    if (const auto& attempt = delivery.clientFinSend; attempt) {
        const Fin fin{attempt->packet, attempt->digest.value_or(FinDigest{})};
        const auto end = fin.End();
        const auto pending = pendingClientFins_.find(flow.id);
        if (pending == pendingClientFins_.end()) return;
        auto& endpoints = pending->second;
        const auto endpoint = endpoints.find(end);
        if (endpoint == endpoints.end()) return;
        auto& state = endpoint->second;
        const auto submitted = std::find(state.inFlight.begin(), state.inFlight.end(), attempt->id);
        if (submitted == state.inFlight.end()) return;
        --proof.clientFinsInFlight;
        if (delivered && !proof.clientFinEnd) {
            proof.clientFinEnd = end;
            proof.clientFinConfirmedSend = attempt->id;
            if (attempt->digest) clientFins_.insert_or_assign(flow.id, fin);
            else clientFins_.erase(flow.id);
            flow.finOut = true;
            flow.lastSeen = Clock::now();
            if (flow.finIn) deadlines_.Set(delivery.key, Due(flow, delivery.key.proto));
        }
        if (delivered && proof.clientFinEnd == end) {
            proof.clientFinConfirmedSend = (std::min)(proof.clientFinConfirmedSend, attempt->id);
            proof.clientFinAcknowledged |= attempt->id <= state.acknowledgedThrough;
            proof.clientFinPayloadAcknowledged |= attempt->id <= state.finalAcknowledgedThrough;
        }
        state.inFlight.erase(submitted);
        if (state.inFlight.empty()) endpoints.erase(endpoint);
        if (endpoints.empty()) pendingClientFins_.erase(pending);
    }
    if (!delivered) return;
    if (const auto& injection = delivery.peerFinInjection; injection && !proof.peerFinEnd &&
        proof.peerNext == injection->receivePosition) {
        // A later send can complete first. Keep evidence of a peer FIN sent
        // before the client FIN regardless of the order of completions.
        auto& known = proof.peerFinInjection;
        if (!known || known->receivePosition != injection->receivePosition || injection->id < known->id)
            known = injection;
    }
    if (!delivery.acknowledgedEnd) return;
    if (delivery.incoming) {
        if (delivery.pendingPeerFinalAckSequence && !proof.peerFinEnd) {
            const auto pending = pendingPeerFins_.find(flow.id);
            if (pending != pendingPeerFins_.end()) {
                auto* endpoint = pending->second.Find(*delivery.pendingPeerFinalAckSequence);
                if (endpoint && endpoint->localAck && IsClientFinEndpoint(flow, *delivery.acknowledgedEnd)) {
                    auto& acks = endpoint->localAck->deliveredPeerFinalAcks;
                    std::erase_if(acks, [&](const auto& ack) { return !IsClientFinEndpoint(flow, ack.first); });
                    auto& through = acks[*delivery.acknowledgedEnd];
                    through = (std::max)(through, delivery.clientFinAckThrough);
                }
            }
        }
        const bool finalAck = delivery.finalAck ||
            (delivery.pendingPeerFinalAckSequence && delivery.pendingPeerFinalAckSequence == proof.peerFinEnd);
        RecordClientFinAck(flow, *delivery.acknowledgedEnd, delivery.clientFinAckThrough, finalAck);
        return;
    }
    if (delivery.peerFinAckThrough && !proof.peerFinEnd) {
        const auto pending = pendingPeerFins_.find(flow.id);
        if (pending != pendingPeerFins_.end()) {
            auto* endpoint = pending->second.Find(*delivery.acknowledgedEnd);
            if (endpoint && endpoint->localAck && endpoint->localAck->through == delivery.peerFinAckThrough) {
                auto& ack = *endpoint->localAck;
                ack.deliveredThrough = delivery.peerFinAckThrough;
                if (delivery.finalAck) ack.finalDeliveredThrough = delivery.peerFinAckThrough;
            }
        }
        return;
    }
    if (proof.peerFinEnd != delivery.acknowledgedEnd ||
        (delivery.peerFinAckThrough && delivery.peerFinAckThrough < proof.peerFinConfirmedSend)) return;
    proof.peerFinAcknowledged = true;
    proof.peerFinPayloadAcknowledged |= delivery.finalAck;
}

void FlowTable::ConfirmSyntheticDirectPacket(SyntheticDirectSend send, const SocketTuple& tuple, const PacketView& packet,
    const PacketContext& address, bool deferred) {
    if (!send.flow) return;
    auto& flow = *send.flow;
    const auto flags = packet.tcp.flags;
    const bool incoming = !address.Outbound;
    const bool handshake = (flags & 0x17) == (incoming ? 0x12 : 0x10);
    auto& proof = *flow.syntheticDirect;
    const bool sameInterface = proof.SameInterface(address);
    if (deferred) Touch(flow, tuple, address.Timestamp, Clock::now(),
        sameInterface && !send.pendingPeerFin && !send.deferredPeerReset ? &packet.tcp : nullptr, incoming);
    if (!sameInterface || flow.reset || send.deferredPeerReset) return;
    if (proof.established) {
        const bool acknowledges = (flags & 0x16) == 0x10;
        if (!incoming && acknowledges && packet.tcp.acknowledgment - *proof.peerNext < 0x80000000u)
            proof.peerNext = packet.tcp.acknowledgment;
    } else if (handshake && incoming && packet.tcp.acknowledgment == *flow.syn + 1) {
        if (proof.peerSyn && *proof.peerSyn != packet.tcp.sequence) flow.syntheticDirect.reset();
        else proof.peerSyn = packet.tcp.sequence;
    } else if (handshake && !incoming && proof.peerSyn && packet.tcp.sequence == *flow.syn + 1 &&
        packet.tcp.acknowledgment == *proof.peerSyn + 1) {
        proof.peerNext = packet.tcp.acknowledgment;
        proof.established = true;
    }
}

void FlowTable::RejectEarlierSyntheticHandshake(const PacketView& packet) {
    const auto found = flows_.find(FlowKey::From(packet.tuple));
    if (found != flows_.end() && found->second.syntheticDirect && found->second.syn != packet.tcp.sequence) {
        clientFins_.erase(found->second.id);
        peerFins_.erase(found->second.id);
        pendingPeerFins_.erase(found->second.id);
        pendingClientFins_.erase(found->second.id);
        found->second.syntheticDirect.reset();
    }
}

void FlowTable::PendingPeerFin::Merge(const PendingPeerFin& other) {
    const auto& packet = other.fin.packet;
    ambiguous |= other.ambiguous || fin.packet.sequence != packet.sequence || fin.packet.flags != packet.flags ||
        fin.packet.acknowledgment != packet.acknowledgment || fin.packet.payloadLength != packet.payloadLength ||
        fin.digest != other.fin.digest;
    firstSend = (std::min)(firstSend, other.firstSend);
}

FlowTable::PendingPeerFin FlowTable::PeerFinEndpoint::Candidate() const {
    auto result = injected ? *injected : inFlight.front().candidate;
    for (const auto& attempt : inFlight) result.Merge(attempt.candidate);
    return result;
}

bool FlowTable::PeerFinEndpoint::Complete(uint64_t id, bool success) {
    const auto attempt = std::find_if(inFlight.begin(), inFlight.end(), [id](const Attempt& entry) {
        return entry.id == id;
    });
    if (attempt == inFlight.end()) return false;
    if (success) {
        if (!firstSuccessfulSend || id < firstSuccessfulSend) firstSuccessfulSend = id;
        if (injected) {
            injected->Merge(attempt->candidate);
            injected->clientFinAckThrough = (std::max)(injected->clientFinAckThrough, attempt->candidate.clientFinAckThrough);
        } else injected = std::move(attempt->candidate);
    }
    inFlight.erase(attempt);
    return true;
}

FlowTable::PeerFinEndpoint* FlowTable::PendingPeerFins::Find(uint32_t end) {
    for (auto& endpoint : endpoints)
        if (endpoint.end == end) return &endpoint;
    return nullptr;
}

bool FlowTable::PendingPeerFins::Register(Fin fin, uint64_t id, uint64_t clientFinAckThrough) {
    auto* endpoint = Find(fin.End());
    if (!endpoint) {
        if (endpoints.size() == MaximumCandidates) return false;
        endpoint = &endpoints.emplace_back(PeerFinEndpoint{fin.End()});
    }
    endpoint->inFlight.push_back({id, {std::move(fin), id, clientFinAckThrough}});
    return true;
}

bool FlowTable::Fin::Matches(const TcpPacketState& tcp, const FinPayload& payload, bool mayOmitPayload) const {
    if (tcp.flags != packet.flags || tcp.acknowledgment != packet.acknowledgment)
        return false;
    if (!tcp.payloadLength && packet.payloadLength) {
        // The second FIN can be retried at its original position without
        // repeating payload that has already been acknowledged.
        return mayOmitPayload && tcp.sequence == packet.sequence + packet.payloadLength;
    }
    if (tcp.sequence != packet.sequence || tcp.payloadLength != packet.payloadLength) return false;
    if (!tcp.payloadLength) return true;
    FinDigest actual;
    return payload.bytes.size() == tcp.payloadLength && payload.hash && payload.hash(payload.bytes, actual) && actual == digest;
}

std::optional<FlowTable::PinnedDirect> FlowTable::SyntheticDirectPin(const PacketView& packet,
    const PacketContext& address, uint32_t fake, uint64_t policyEpoch, Clock::time_point now, const FinPayload& payload) {
    const bool barePeerReset = !address.Outbound && packet.tcp.flags == 4;
    if (packet.tuple.ipv6 || packet.tuple.protocol != 6 ||
        (!barePeerReset && (packet.tcp.flags & 0x12) != 0x10)) return std::nullopt;
    if ((packet.tcp.flags & 4) && ((packet.tcp.flags & 1) || packet.tcp.payloadLength)) return std::nullopt;
    auto tuple = address.Outbound ? packet.tuple : packet.IncomingTuple();
    tuple.remoteIp = fake;
    const auto found = flows_.find(FlowKey::From(tuple));
    if (found == flows_.end()) return std::nullopt;
    const auto& flow = found->second;
    if (!flow.syntheticDirect || !flow.syntheticDirect->peerSyn || !flow.syn || !flow.owner ||
        !flow.owner->owner->endpointId || !Exact(flow.owner->tuple, tuple) || !flow.syntheticDirect->SameInterface(address) ||
        flow.syntheticDirect->policyEpoch != policyEpoch || flow.recheck || flow.policyRejected || flow.reset ||
        !Usable(flow, 6, now) || address.Timestamp < flow.first ||
        flow.route.kind != FlowRoute::Kind::Direct || !flow.route.translatedIp ||
        !flow.owner->Eligible(tuple, address.Timestamp, false, Millis(now))) return std::nullopt;
    const auto latest = sockets_.Find(tuple, address.Timestamp, false, now);
    if (!latest || latest->id != flow.owner->id || latest->owner != flow.owner->owner) return std::nullopt;
    if (!flow.syntheticDirect->established && (!address.Outbound || (packet.tcp.flags & 5) ||
        packet.tcp.sequence != *flow.syn + 1 || packet.tcp.acknowledgment != *flow.syntheticDirect->peerSyn + 1))
        return std::nullopt;
    if (!address.Outbound && packet.tuple.localIp != flow.route.translatedIp) return std::nullopt;
    const auto& proof = *flow.syntheticDirect;
    // If the ordinary path exceeded the pending budget, an unrecorded FIN
    // may have arrived. Do not infer its close state from pinned FINs or resets.
    if ((proof.pendingPeerFinOverflow || proof.peerFinOverflowInFlight) && !proof.peerFinEnd && (packet.tcp.flags & 5))
        return std::nullopt;
    if (barePeerReset && (!proof.established || proof.peerFinAmbiguous || proof.peerNext != packet.tcp.sequence))
        return std::nullopt;
    const auto& injection = proof.peerFinInjection;
    const bool pendingClose = proof.clientFinEnd && !proof.peerFinEnd && injection &&
        proof.peerNext == injection->receivePosition;
    if (barePeerReset && pendingClose) return std::nullopt;
    const auto& sent = address.Outbound ? proof.clientFinEnd : proof.peerFinEnd;
    const bool bothFins = flow.finIn && flow.finOut;
    const auto& received = address.Outbound ? proof.peerFinEnd : proof.clientFinEnd;
    if (packet.tcp.flags & 1) {
        const auto end = packet.tcp.sequence + packet.tcp.payloadLength + 1u;
        if (sent && end != *sent) return std::nullopt;
        if (sent) {
            const bool incoming = !address.Outbound;
            const auto& retries = incoming ? peerFins_ : clientFins_;
            const auto fin = retries.find(flow.id);
            if (fin == retries.end() || (incoming && proof.peerFinAmbiguous)) return std::nullopt;

            // A still-pending attempt may change which FIN was sent first.
            // Grant second-FIN retry rules only once that ordering is known.
            auto firstPossibleClientFin = proof.clientFinConfirmedSend;
            if (proof.clientFinEnd) {
                const auto pending = pendingClientFins_.find(flow.id);
                if (pending != pendingClientFins_.end()) {
                    const auto endpoint = pending->second.find(*proof.clientFinEnd);
                    if (endpoint != pending->second.end())
                        firstPossibleClientFin = (std::min)(firstPossibleClientFin, endpoint->second.inFlight.front());
                }
            }
            const bool second = incoming
                ? proof.clientFinConfirmedSend && proof.clientFinConfirmedSend < proof.peerFinFirstPossibleSend
                : (proof.peerFinEnd ? proof.peerFinConfirmedSend < firstPossibleClientFin
                    : pendingClose && injection->id < firstPossibleClientFin);
            const bool acknowledged = incoming ? proof.peerFinAcknowledged : proof.clientFinAcknowledged;
            const bool payloadAcknowledged = incoming ? proof.peerFinPayloadAcknowledged : proof.clientFinPayloadAcknowledged;
            if ((!second && (bothFins || pendingClose) && acknowledged) ||
                !fin->second.Matches(packet.tcp, payload, second && payloadAcknowledged)) return std::nullopt;
        }
        if (address.Outbound && !sent && proof.clientFinAfterPeerFin.has_value()) {
            const auto fin = clientFins_.find(flow.id);
            if (fin == clientFins_.end() || !fin->second.Matches(packet.tcp, payload)) return std::nullopt;
        }
        if (!address.Outbound && !sent) {
            const auto pending = pendingPeerFins_.find(flow.id);
            if (pending != pendingPeerFins_.end()) {
                // Retry only a known, exact candidate. A new FIN may begin at
                // the last receive position reported by the local stack.
                if (const auto* endpoint = pending->second.Find(end)) {
                    const auto candidate = endpoint->Candidate();
                    if (candidate.ambiguous || !candidate.fin.Matches(packet.tcp, payload)) return std::nullopt;
                } else {
                    const auto& endpoints = pending->second.endpoints;
                    if (packet.tcp.sequence != *proof.peerNext ||
                        endpoints.size() == PendingPeerFins::MaximumCandidates) return std::nullopt;
                    // A FIN already seen at this sequence cannot move to a new endpoint.
                    if (std::any_of(endpoints.begin(), endpoints.end(), [&](const PeerFinEndpoint& endpoint) {
                        return endpoint.Candidate().fin.packet.sequence == packet.tcp.sequence;
                    })) return std::nullopt;
                }
            }
        }
    }
    if (address.Outbound && sent && !received && (packet.tcp.flags & 0x16) == 0x10) {
        const auto advance = packet.tcp.acknowledgment - *proof.peerNext;
        if (advance && advance < 0x80000000u) {
            const auto pending = pendingPeerFins_.find(flow.id);
            if (pending != pendingPeerFins_.end()) {
                const bool finalAck = (packet.tcp.flags & 0x3f) == 0x10 && !packet.tcp.payloadLength &&
                    packet.tcp.sequence == *sent;
                // An ACK at a pending FIN's end must have the final ACK shape.
                // A pure close ACK that stops at an injected FIN's sequence
                // accounts for its payload but omits the FIN's sequence byte.
                if (pending->second.Find(packet.tcp.acknowledgment) && !finalAck) return std::nullopt;
                if (pendingClose && finalAck) {
                    const auto* shortAck = pending->second.Find(packet.tcp.acknowledgment + 1u);
                    if (shortAck) {
                        const auto candidate = shortAck->Candidate();
                        if (candidate.fin.packet.sequence == *proof.peerNext && candidate.fin.packet.payloadLength)
                            return std::nullopt;
                    }
                }
            }
        }
    }
    if (bothFins) {
        // After both FINs, allow final ACKs and validated FIN retries.
        // The first FIN can only be retried until its ACK has crossed this path.
        if (!sent || !received) return std::nullopt;
        if (barePeerReset) {
            if (proof.clientFinAfterPeerFin.value_or(false) || proof.clientFinAcknowledged) return std::nullopt;
            if (!proof.peerFinObservedByClient || packet.tcp.sequence != *sent) return std::nullopt;
        } else if (!(packet.tcp.flags & 1) && ((packet.tcp.flags & 0x3f) != 0x10 ||
            packet.tcp.payloadLength || packet.tcp.sequence != *sent || packet.tcp.acknowledgment != *received))
            return std::nullopt;
    }
    return PinnedDirect{flow.id, flow.syntheticDirect->revision, flow.route.translatedIp, flow.syntheticDirect->path};
}

void FlowTable::ConfirmSyntheticDirectPath(const SocketTuple& tuple, uint64_t generation, uint64_t revision) {
    const auto found = flows_.find(FlowKey::From(tuple));
    if (found != flows_.end() && found->second.id == generation && found->second.syntheticDirect)
        found->second.syntheticDirect->revision = revision;
}

FlowTable::Decision FlowTable::Lookup(const PacketView& packet, int64_t timestamp, Clock::time_point now,
    Observation observation) {
    const auto key = FlowKey::From(packet.tuple);
    auto found = flows_.find(key);
    if (found == flows_.end()) return {};
    auto& flow = found->second;
    if (timestamp < flow.first) return {Action::Drop, {}, flow.id, {}, "older_flow_generation"};
    if (!flow.ownerIndependent) {
        const auto revision = sockets_.Version(packet.tuple);
        if (revision != flow.socketVersion) {
            RefreshSuccessor(flow, packet.tuple, now);
            flow.socketVersion = revision;
        }
    }
    const bool replaced = flow.successor && flow.successor->owner->timestamp <= timestamp &&
        (!flow.owner || flow.successor->owner != flow.owner->owner);
    if (packet.tuple.protocol == 6 && !replaced && Usable(flow, 6, now) &&
        (!packet.syn || (flow.seeded && !flow.syn) || (flow.syn && *flow.syn == packet.tcp.sequence))) {
        if (flow.policyRejected) return {Action::Drop, {}, flow.id, {}, TcpPolicyChanged};
        if (flow.recheck) return {Action::Classify, {}, flow.id, {}, "policy_changed"};
        if (packet.syn && !flow.syn) flow.syn = packet.tcp.sequence;
        if (observation == Observation::Observe) Touch(flow, packet.tuple, timestamp, now, &packet.tcp, false);
        return {Action::Send, flow.route, flow.id, flow.owner, "saved_tcp_route"};
    }
    if (packet.tuple.protocol == 17 && !replaced && now < Due(flow, 17) &&
        (flow.ownerIndependent || (flow.owner && flow.owner->Eligible(packet.tuple, timestamp, false, Millis(now))) ||
            (!flow.owner && flow.route.kind == FlowRoute::Kind::Direct))) {
        if (flow.recheck) return {Action::Classify, {}, flow.id, {}, "policy_changed"};
        Touch(flow, packet.tuple, timestamp, now, nullptr, false);
        return {Action::Send, flow.route, flow.id, flow.owner, "saved_udp_route"};
    }
    if (packet.tuple.protocol == 6 && packet.syn && flow.owner && !replaced && flow.syn &&
        *flow.syn != packet.tcp.sequence)
        return {Action::Wait, {}, flow.id, {}, "syn_generation_unresolved"};
    if (packet.tuple.protocol == 6 && !packet.syn && replaced)
        return {Action::Wait, {}, flow.id, {}, "tcp_generation_awaiting_syn"};
    return {Action::Classify, {}, flow.id, {}, "route_needs_owner"};
}

bool FlowTable::Commit(const PacketView& packet, int64_t timestamp, const RouteDecision& decision, Clock::time_point now, const char** failure) {
    const auto reject = [failure](const char* detail) {
        if (failure) *failure = detail;
        return false;
    };
    const auto key = FlowKey::From(packet.tuple);
    auto existing = flows_.find(key);
    if (existing == flows_.end() && flows_.size() >= 65536) return reject("capacity");
    const auto revision = decision.ownerIndependent ? 0 : sockets_.Version(packet.tuple);
    if (!decision.ownerIndependent && decision.owner) {
        if (!decision.owner->Eligible(packet.tuple, timestamp, packet.syn, Millis(now))) return reject("owner_ineligible");
        auto latest = sockets_.Find(packet.tuple, timestamp, packet.syn, now);
        if (!latest || latest->owner != decision.owner->owner) return reject("owner_changed");
    }
    const auto& route = decision.route;
    if (existing != flows_.end()) {
        auto& old = existing->second;
        if (timestamp < old.first) return reject("older_timestamp");
        if (!decision.ownerIndependent && packet.tuple.protocol == 6 && old.owner && decision.owner &&
            old.owner->owner != decision.owner->owner && !packet.syn) return reject("new_owner_without_syn");
        if (!decision.ownerIndependent && packet.tuple.protocol == 6 && old.owner && decision.owner &&
            old.owner->owner == decision.owner->owner && packet.syn && old.syn &&
            *old.syn != packet.tcp.sequence) return reject("syn_sequence_changed");
        const bool sameTcp = packet.tuple.protocol == 6 && (!packet.syn ||
            (old.syn && *old.syn == packet.tcp.sequence &&
                (!old.owner || !decision.owner || old.owner->owner == decision.owner->owner)));
        if (sameTcp && old.policyRejected) return reject(TcpPolicyChanged);
        if (sameTcp && old.recheck) {
            if (route.kind != old.route.kind || route.serverId != old.route.serverId) {
                // Keep the wire tuple indexed so late replies cannot bypass the rejected generation.
                old.route.kind = FlowRoute::Kind::Unavailable;
                old.recheck = false;
                old.policyRejected = true;
                return reject(TcpPolicyChanged);
            }
            // Revalidate the exit without replacing the TCP generation or its peer.
            if (route.policyAddress) old.route.policyAddress = route.policyAddress;
            old.evidence = decision.evidence;
            old.recheck = false;
            return true;
        }
    }
    auto wire = key;
    if (route.translatedIp) wire.dstIp = route.translatedIp;
    auto reverse = reverse_.find({wire, route.serverId});
    if (reverse != reverse_.end() && !(reverse->second == key)) return reject("reverse_collision");
    if (!(wire == key)) {
        auto native = flows_.find(wire);
        if (native != flows_.end() && native->second.route.serverId == route.serverId &&
            !native->second.route.translatedIp) return reject("native_collision");
    }
    if (existing != flows_.end()) {
        auto& old = existing->second;
        if (!RetireUdpWire(key, old.route, route, now)) {
            // Leave the previous wire mapping in place and deny its use until the change can be recorded.
            old.recheck = true;
            return reject("retired_udp_wire_capacity");
        }
        RemoveReverse(key, old);
    }
    Flow flow;
    flow.id = ++nextId_;
    flow.first = timestamp;
    if (!decision.ownerIndependent) flow.owner = decision.owner;
    flow.ownerIndependent = decision.ownerIndependent;
    flow.route = decision.route;
    flow.evidence = decision.evidence;
    flow.lastSeen = now;
    flow.socketVersion = revision;
    if (packet.tuple.protocol == 6 && packet.syn) flow.syn = packet.tcp.sequence;
    Touch(flow, packet.tuple, timestamp, now, packet.tuple.protocol == 6 ? &packet.tcp : nullptr, false);
    flows_.insert_or_assign(key, std::move(flow));
    if (route.translatedIp) reverse_.insert_or_assign({wire, route.serverId}, key);
    deadlines_.Set(key, Due(flows_.at(key), packet.tuple.protocol));
    return true;
}

FlowTable::Decision FlowTable::Expire(const PacketView& packet, int64_t timestamp, Clock::time_point now) {
    auto decision = Lookup(packet, timestamp, now);
    if (decision.action == Action::Send || decision.action == Action::Drop) return decision;
    auto found = flows_.find(FlowKey::From(packet.tuple));
    if (found != flows_.end() && (found->second.recheck || found->second.route.kind != FlowRoute::Kind::Direct ||
        found->second.route.translatedIp || (packet.tuple.protocol == 6 && (packet.syn || found->second.successor)))) {
        const char* reason = "tcp_generation_unresolved";
        if (packet.tuple.protocol != 6) reason = found->second.route.kind == FlowRoute::Kind::Direct ?
            "known_translated_owner_unresolved" : "known_tunnel_owner_unresolved";
        return {Action::Drop, {}, found->second.id, {}, reason, decision.reason};
    }
    if (found == flows_.end() && !Commit(packet, timestamp, {}, now))
        return {Action::Drop, {}, 0, {}, flows_.size() >= 65536 ? "flow_capacity" : "flow_wire_collision"};
    return {Action::Send, {}, flows_.at(FlowKey::From(packet.tuple)).id, {}, "owner_deadline_direct"};
}

std::optional<uint32_t> FlowTable::Inbound(const PacketView& packet, int64_t timestamp, size_t server,
    Clock::time_point now, bool reverse, ReplyConflict* conflict, uint64_t* deferredSyntheticGeneration) {
    if (conflict) *conflict = ReplyConflict::None;
    auto tuple = packet.IncomingTuple();
    auto key = FlowKey::From(tuple);
    bool translated = false;
    bool retired = false;
    if (reverse) {
        const ReverseKey wire{key, server};
        const auto mapping = reverse_.find(wire);
        if (mapping != reverse_.end()) {
            key = mapping->second;
            tuple.remoteIp = key.dstIp;
            translated = true;
        } else if (tuple.protocol == 17) {
            if (server) {
                const auto previous = retiredTunnelUdpWires_.find(wire);
                retired = previous != retiredTunnelUdpWires_.end() && now < previous->second;
            } else {
                const auto previous = retiredDirectUdpWires_.find(wire.flow);
                retired = previous != retiredDirectUdpWires_.end() && now < previous->second;
            }
            if (retired && conflict) *conflict = ReplyConflict::Policy;
        }
    }
    auto found = flows_.find(key);
    if (found == flows_.end()) return {};
    auto& flow = found->second;
    if (!Usable(flow, tuple.protocol, now)) return {};
    if (flow.recheck || flow.route.kind == FlowRoute::Kind::Unavailable) {
        if (conflict) *conflict = ReplyConflict::Policy;
        return {};
    }
    // A missing mapping alone is inconclusive. Only report a conflict
    // against a live generation, including the interval before its next send.
    if (!retired && conflict) *conflict = ReplyConflict::Generation;
    if (timestamp < flow.first) return {};
    if ((flow.route.kind == FlowRoute::Kind::Tunnel ? flow.route.serverId != server : server != 0) ||
        (reverse && !translated && flow.route.translatedIp)) return {};
    if (!flow.ownerIndependent) {
        const auto revision = sockets_.Version(tuple);
        if (revision != flow.socketVersion) {
            RefreshSuccessor(flow, tuple, now);
            flow.socketVersion = revision;
        }
    }
    if (flow.successor && timestamp >= flow.successor->owner->timestamp &&
        (!flow.owner || flow.successor->owner != flow.owner->owner)) return {};
    if (tuple.protocol == 17 && flow.owner && !flow.owner->Eligible(tuple, timestamp, false, Millis(now))) return {};
    if (conflict) *conflict = ReplyConflict::None;
    // The runtime must verify a translated direct TCP reply's path before
    // FIN or RST can change the state of its confirmed flow.
    if (deferredSyntheticGeneration && translated && tuple.protocol == 6 && flow.syntheticDirect)
        *deferredSyntheticGeneration = flow.id;
    else Touch(flow, tuple, timestamp, now, tuple.protocol == 6 ? &packet.tcp : nullptr, true);
    if (translated) return key.dstIp;
    return {};
}

void FlowTable::Servers(const std::unordered_set<size_t>& live) {
    for (auto& item : flows_) if (item.second.route.kind == FlowRoute::Kind::Tunnel &&
        !live.count(item.second.route.serverId)) {
        item.second.route.kind = FlowRoute::Kind::Unavailable;
        item.second.recheck = false;
        item.second.policyRejected = item.first.proto == 6;
    }
}

void FlowTable::Cleanup(Clock::time_point now, size_t budget) {
    ExpireRetiredUdpWires(now, budget);
    FlowKey key{};
    std::vector<Probe> probes;
    while (budget-- && deadlines_.PopDue(now, key)) {
        auto found = flows_.find(key);
        if (found == flows_.end()) continue;
        const auto due = Due(found->second, key.proto);
        if (due > now) deadlines_.Set(key, due);
        else if (CanProbe(found->second, key.proto)) {
            probes.push_back({key, found->second.id, found->second.lastSeen, found->second.owner, ++found->second.probeVersion});
            deadlines_.Set(key, now + std::chrono::seconds(30));
        } else { RemoveReverse(key, found->second); flows_.erase(found); }
    }
    if (!probes.empty()) probe_(std::move(probes));
}

void FlowTable::Probed(const Probe& probe, std::optional<bool> present, Clock::time_point now) {
    auto found = flows_.find(probe.key);
    if (found == flows_.end() || found->second.id != probe.id || found->second.lastSeen != probe.activity ||
        !CanProbe(found->second, probe.key.proto) || found->second.probeVersion != probe.version) return;
    if (present && !*present) {RemoveReverse(probe.key, found->second); flows_.erase(found);}
    else deadlines_.Set(probe.key, now + std::chrono::seconds(present ? 60 : 30));
}

std::optional<uint32_t> FlowTable::Reverse(const SocketTuple& wire, size_t server, int64_t timestamp, Clock::time_point now) const {
    auto mapping = reverse_.find({FlowKey::From(wire), server});
    if (mapping == reverse_.end()) return {};
    auto found = flows_.find(mapping->second);
    if (found == flows_.end() || found->second.first > timestamp || !Usable(found->second, wire.protocol, now) ||
        found->second.route.kind == FlowRoute::Kind::Unavailable) return {};
    return mapping->second.dstIp;
}

size_t FlowTable::Size() const { return flows_.size(); }

void FlowTable::Clear() {
    flows_.clear(); deadlines_.Clear(); reverse_.clear();
    clientFins_.clear(); peerFins_.clear(); pendingPeerFins_.clear(); pendingClientFins_.clear();
    retiredTunnelUdpWires_.clear(); retiredDirectUdpWires_.clear(); retiredUdpDeadlines_.Clear();
}

Clock::time_point FlowTable::Due(const Flow& flow, uint8_t protocol) {
    return flow.lastSeen + (protocol == 17 ? udpIdleTimeout :
        std::chrono::minutes(flow.reset || (flow.finIn && flow.finOut) ? 4 : 124));
}

bool FlowTable::CanProbe(const Flow& flow, uint8_t protocol) const {
    return probe_ && protocol == 6 && flow.owner && !flow.reset && !(flow.finIn && flow.finOut) &&
        !flow.owner->activity->closed.load() && !flow.owner->activity->cutoff.load();
}

void FlowTable::RefreshSuccessor(Flow& flow, const SocketTuple& tuple, Clock::time_point now) {
    const auto baseline = flow.owner && !flow.seeded && !flow.owner->owner->snapshot ? flow.owner->owner->timestamp : flow.first;
    const bool provisional = tuple.protocol == 6 && flow.syn && flow.owner &&
        flow.owner->owner->origin == SocketOrigin::Bind && !flow.owner->tuple.remotePort &&
        flow.owner->Eligible(tuple, flow.first, true, Millis(now));
    OwnerRecord refinement;
    auto next = sockets_.Successor(tuple, baseline, now, provisional ? flow.owner : nullptr, flow.first, refinement);
    if (refinement && (!flow.successor || flow.successor->id == refinement->id)) {
        flow.owner = refinement;
        flow.successor.reset();
        if (next && next->id == refinement->id) return;
    }
    if (next && (!flow.successor || next->owner->timestamp > flow.successor->owner->timestamp)) flow.successor = std::move(next);
}

bool FlowTable::Usable(const Flow& flow, uint8_t protocol, Clock::time_point now) const {
    return now < Due(flow, protocol) || CanProbe(flow, protocol);
}

bool FlowTable::ReverseKey::operator==(const ReverseKey& other) const {return server == other.server && flow == other.flow;}

size_t FlowTable::ReverseHash::operator()(const ReverseKey& key) const {return FlowKeyHash{}(key.flow) ^ (key.server * 0x9e3779b9);}

void FlowTable::RemoveReverse(const FlowKey& key, const Flow& flow) {
    if (flow.syntheticDirect) {
        pendingPeerFins_.erase(flow.id);
        pendingClientFins_.erase(flow.id);
    }
    if (flow.syntheticDirect && flow.syntheticDirect->clientFinAfterPeerFin.has_value()) clientFins_.erase(flow.id);
    if (flow.syntheticDirect && flow.finIn) peerFins_.erase(flow.id);
    if (!flow.route.translatedIp) return;
    auto wire = key; wire.dstIp = flow.route.translatedIp;
    auto found = reverse_.find({wire, flow.route.serverId});
    if (found != reverse_.end() && found->second == key) reverse_.erase(found);
}

bool FlowTable::RetireUdpWire(const FlowKey& key, const FlowRoute& old, const FlowRoute& next, Clock::time_point now) {
    if (key.proto != 17 || !old.translatedIp || (next.kind != FlowRoute::Kind::Unavailable &&
        next.serverId == old.serverId && next.translatedIp == old.translatedIp)) return true;

    ReverseKey wire{key, old.serverId};
    wire.flow.dstIp = old.translatedIp;
    const bool recorded = wire.server ? retiredTunnelUdpWires_.contains(wire) : retiredDirectUdpWires_.contains(wire.flow);
    if (!recorded && retiredUdpDeadlines_.Size() >= MaximumRetiredUdpWires) {
        ExpireRetiredUdpWires(now, 1);
        if (retiredUdpDeadlines_.Size() >= MaximumRetiredUdpWires) return false;
    }
    const auto deadline = now + udpIdleTimeout;
    if (wire.server) retiredTunnelUdpWires_.insert_or_assign(wire, deadline);
    else retiredDirectUdpWires_.insert_or_assign(wire.flow, deadline);
    retiredUdpDeadlines_.Set(wire, deadline);
    return true;
}

void FlowTable::ExpireRetiredUdpWires(Clock::time_point now, size_t budget) {
    ReverseKey wire{};
    while (budget-- && retiredUdpDeadlines_.PopDue(now, wire)) {
        if (wire.server) retiredTunnelUdpWires_.erase(wire);
        else retiredDirectUdpWires_.erase(wire.flow);
    }
}

void FlowTable::Touch(Flow& flow, const SocketTuple& tuple, int64_t timestamp, Clock::time_point now,
    const TcpPacketState* tcp, bool incoming) {
    const bool previouslyShort = flow.reset || (flow.finOut && flow.finIn);
    flow.lastSeen = now;
    if (tcp) {
        flow.reset |= (tcp->flags & 4) != 0;
        if (tcp->flags & 1) {
            if (incoming) flow.finIn = true;
            else if (!flow.syntheticDirect || !flow.syntheticDirect->established) flow.finOut = true;
        }
    }
    if (!previouslyShort && (flow.reset || (flow.finOut && flow.finIn)))
        deadlines_.Set(FlowKey::From(tuple), Due(flow, tuple.protocol));
    if (flow.owner && flow.owner->Eligible(tuple, timestamp, false, Millis(now)))
        flow.owner->activity->Touch(Millis(now));
}

}
