#include "ClientStore.h"
#include <cassert>
#include <cstdio>
#include <fstream>
#include <iostream>
#include <sqlite3.h>
#include <sys/stat.h>
#include <unistd.h>

using namespace miga::v2;

void CheckLegacyRoles(const std::string &path)
{
    sqlite3 *db = nullptr;
    assert(sqlite3_open(path.c_str(), &db) == SQLITE_OK && chmod(path.c_str(), 0600) == 0);
    assert(sqlite3_exec(db,
        "CREATE TABLE clients(id BLOB PRIMARY KEY,secret BLOB NOT NULL,name TEXT NOT NULL,"
        "max_connections INTEGER NOT NULL,revoked INTEGER NOT NULL DEFAULT 0);"
        "CREATE TABLE client_issuances(server_key TEXT NOT NULL,request TEXT NOT NULL,"
        "client BLOB NOT NULL UNIQUE REFERENCES clients(id),name TEXT NOT NULL,lim INTEGER NOT NULL,"
        "host TEXT NOT NULL,first_port INTEGER NOT NULL,last_port INTEGER NOT NULL,PRIMARY KEY(server_key,request));"
        "INSERT INTO clients VALUES(X'01000000000000000000000000000000',zeroblob(32),'Legacy renamed',6,0);"
        "INSERT INTO clients VALUES(X'02000000000000000000000000000000',zeroblob(32),'Legacy revoked',2,1);"
        "INSERT INTO client_issuances VALUES('server','aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',"
        "X'01000000000000000000000000000000','Legacy',3,'192.0.2.1',11000,11100);",
        nullptr, nullptr, nullptr) == SQLITE_OK);
    assert(sqlite3_close(db) == SQLITE_OK);
    const ClientId existing{1}, revoked{2};
    const std::string request(32, 'a');
    {
        ClientStore store;
        assert(store.Open(path));
        ClientRecord loaded;
        assert(store.Get(existing, loaded) && loaded.name == "Legacy renamed" && loaded.maxConnections == 6 &&
               loaded.secret == AccessSecret{} && loaded.role == ClientRole::User && !loaded.revoked && loaded.revision == 0 && loaded.expiresAt == 0);
        assert(store.Get(revoked, loaded) && loaded.name == "Legacy revoked" && loaded.maxConnections == 2 &&
               loaded.secret == AccessSecret{} && loaded.role == ClientRole::User && loaded.revoked);
        assert(!store.IsActiveAdmin(existing) && !store.IsActiveAdmin(revoked) && !store.IsActiveAdmin(ClientId{}));
        assert(!store.Update(existing, std::nullopt, std::nullopt, ClientRole::Admin));
        assert(!store.IsActiveAdmin(existing));
        assert(store.Add(ClientRecord{ClientId{4}, AccessSecret{}, "First admin", 1, false, ClientRole::Admin}));
        const ClientId adminOperation{9};
        assert(store.HasAdminMutation(ClientId{4}, adminOperation) == false);
        assert(store.ClaimAdminMutation(ClientId{4}, adminOperation, AccessSecret{7}) == AdminMutationClaim::New);
        ClientRecord otherAdmin{ClientId{3}, AccessSecret{}, "Second admin", 1, false, ClientRole::Admin};
        assert(store.Add(otherAdmin));
        assert(store.Update(otherAdmin.id, {}, {}, {}, 0, 1));
        bool expired = false;
        assert(store.IsRevoked(otherAdmin.id, expired) && expired);
        assert(store.Get(otherAdmin.id, loaded) && loaded.revoked && loaded.expiresAt == 1);
        assert(store.ReadActiveAdmin(otherAdmin.id) == false);
        assert(!store.Update(otherAdmin.id, {}, {}, {}, 0, 0));
        assert(store.Update(otherAdmin.id, {}, {}, {}, 1, 0));
        assert(store.IsActiveAdmin(otherAdmin.id));
        assert(store.HasAdminMutation(otherAdmin.id, adminOperation) == false);
        assert(store.ClaimAdminMutation(otherAdmin.id, adminOperation, AccessSecret{8}) == AdminMutationClaim::New);
        assert(store.HasLocalAdminMutation(adminOperation) == false);
        assert(store.ClaimLocalAdminMutation(adminOperation, AccessSecret{9}) == AdminMutationClaim::New);
        assert(store.Update(existing, std::nullopt, 9, std::nullopt, 0));
        assert(!store.Update(existing, std::nullopt, 11, std::nullopt, 0));
        assert(!store.Update(existing, std::nullopt, std::nullopt, ClientRole::Admin, 0));
        assert(!store.Revoke(existing, 0));
        assert(!store.Update(existing, "", 9, ClientRole::User));
        assert(!store.Update(revoked, std::nullopt, std::nullopt, ClientRole::Admin));
    }
    assert(sqlite3_open(path.c_str(), &db) == SQLITE_OK);
    assert(sqlite3_exec(db, "UPDATE session_admin_mutations SET slot=65536 WHERE initiator=X'04000000000000000000000000000000'",
                        nullptr, nullptr, nullptr) == SQLITE_OK);
    assert(sqlite3_close(db) == SQLITE_OK);
    {
        ClientStore store;
        assert(store.Open(path));
        assert(store.HasAdminMutation(ClientId{4}, ClientId{9}) == true);
        assert(store.HasAdminMutation(ClientId{4}, ClientId{10}) == false);
        assert(store.ClaimAdminMutation(ClientId{4}, ClientId{9}, AccessSecret{7}) == AdminMutationClaim::Existing);
        assert(store.ClaimAdminMutation(ClientId{4}, ClientId{9}, AccessSecret{8}) == AdminMutationClaim::Conflict);
        assert(store.ClaimAdminMutation(ClientId{4}, ClientId{10}, AccessSecret{7}) == AdminMutationClaim::Full);
        assert(store.ClaimAdminMutation(ClientId{3}, ClientId{9}, AccessSecret{8}) == AdminMutationClaim::Existing);
        assert(store.HasLocalAdminMutation(ClientId{9}) == true);
        assert(store.ClaimLocalAdminMutation(ClientId{9}, AccessSecret{9}) == AdminMutationClaim::Existing);
        assert(store.ClaimLocalAdminMutation(ClientId{9}, AccessSecret{8}) == AdminMutationClaim::Conflict);
        ClientRecord original;
        assert(store.Get(existing, original) && original.role == ClientRole::User &&
               original.name == "Legacy renamed" && original.maxConnections == 9 && original.revision == 1);
        ClientRecord replay;
        replay.name = "Legacy";
        replay.maxConnections = 3;
        replay.role = ClientRole::Admin;
        std::string host = "192.0.2.2";
        uint16_t first = 12000, last = 12100;
        assert(store.AddOnce(request, "server", replay, host, first, last) == "request_conflict");
        replay.role = ClientRole::User;
        assert(store.AddOnce(request, "server", replay, host, first, last).empty());
        assert(replay.id == existing && replay.secret == original.secret && replay.role == ClientRole::User &&
               host == "192.0.2.1" && first == 11000 && last == 11100);
        assert(store.Revoke(ClientId{4}));
        assert(store.Revoke(existing));
        assert(!store.IsActiveAdmin(existing));
        replay.name = "Legacy";
        replay.maxConnections = 3;
        replay.role = ClientRole::User;
        assert(store.AddOnce(request, "server", replay, host, first, last) == "client_revoked");
    }
    assert(sqlite3_open(path.c_str(), &db) == SQLITE_OK);
    sqlite3_stmt *count = nullptr;
    assert(sqlite3_prepare_v2(db, "SELECT COUNT(*) FROM session_admin_mutations", -1, &count, nullptr) == SQLITE_OK);
    assert(sqlite3_step(count) == SQLITE_ROW && sqlite3_column_int(count, 0) == 1);
    sqlite3_finalize(count);
    assert(sqlite3_close(db) == SQLITE_OK);
    {
        ClientStore store;
        assert(store.Open(path));
        assert(sqlite3_open(path.c_str(), &db) == SQLITE_OK);
        assert(sqlite3_exec(db, "DROP TABLE session_admin_mutations", nullptr, nullptr, nullptr) == SQLITE_OK);
        assert(sqlite3_close(db) == SQLITE_OK);
        assert(!store.HasAdminMutation(ClientId{3}, ClientId{9}).has_value());
    }
    assert(unlink(path.c_str()) == 0);
}

void CheckInvitationRemoval(const std::string &path)
{
    const ClientId admin{1}, expired{2}, disabled{3}, revoked{4}, unclaimed{5}, other{6};
    {
        ClientStore store;
        assert(store.Open(path));
        assert(store.Add(ClientRecord{admin, {}, "Admin", 1, false, ClientRole::Admin}));
        ClientRecord past{expired, {}, "Tablet"};
        past.expiresAt = 1;
        assert(store.Add(past));
        assert(store.Add(ClientRecord{disabled, {}, "Tablet"}));
        assert(store.Add(ClientRecord{revoked, {}, "Legacy"}));
        ClientRecord pending{unclaimed, {}, "Pending", 1, false, ClientRole::Admin};
        pending.pendingClaim = true;
        assert(store.Add(pending));
        assert(store.Add(ClientRecord{other, {}, "Tablet"}));
        assert(store.Revoke(revoked, 0));
        sqlite3 *db = nullptr;
        assert(sqlite3_open(path.c_str(), &db) == SQLITE_OK);
        assert(sqlite3_exec(db, "UPDATE clients SET disabled=1 WHERE id=X'03000000000000000000000000000000'",
                            nullptr, nullptr, nullptr) == SQLITE_OK);
        ClientRemoval state;
        assert(store.ReadRemoval(expired, state) && state.found && state.expired && !state.revoked && !state.blocked);
        assert(store.ReadRemoval(disabled, state) && state.found && state.disabled && !state.revoked);
        assert(store.ReadRemoval(revoked, state) && state.found && state.revoked && !state.blocked);
        assert(store.ReadRemoval(unclaimed, state) && state.found && state.pendingClaim);
        assert(store.ReadRemoval(ClientId{99}, state) && !state.found);
        assert(store.DeleteClient(admin, 0, &admin) == "permission_denied");
        assert(store.DeleteClient(expired, 0, &other) == "permission_denied");
        assert(store.DeleteClient(expired, 1, &admin) == "revision_conflict");
        std::vector<ClientRecord> listed;
        assert(store.ListActive(nullptr, 10, listed) && listed.size() == 5);
        assert(store.List(listed) && listed.size() == 6);
        assert(store.DeleteClient(expired, 0, &admin).empty());
        assert(store.DeleteClient(disabled, 0, &admin).empty());
        assert(store.DeleteClient(revoked, 1, &admin).empty());
        assert(store.DeleteClient(unclaimed, 0, &admin).empty());
        assert(store.ReadRemoval(expired, state) && state.blocked && !state.complete && state.revision == 0);
        assert(!store.ClaimInvitation(unclaimed, ClientId{42}, AccessSecret{1}));
        assert(!store.Update(expired, {}, {}, {}, {}, 0));
        assert(sqlite3_exec(db, "UPDATE clients SET revoked=0,disabled=0", nullptr, nullptr, nullptr) == SQLITE_CONSTRAINT);
        assert(sqlite3_close(db) == SQLITE_OK);
    }
    {
        ClientStore store;
        assert(store.Open(path));
        std::vector<ClientId> pending;
        assert(store.PendingClientRemovals(pending) && pending == (std::vector<ClientId>{expired, disabled, revoked, unclaimed}));
        for (const auto &id : pending)
            assert(store.CompleteClientRemoval(id));
        assert(store.PendingClientRemovals(pending) && pending.empty());
        assert(store.DeleteClient(expired, 0, &admin).empty());
        ClientRemoval state;
        assert(store.ReadRemoval(expired, state) && state.blocked && state.complete);
        assert(!store.Add(ClientRecord{expired, {}, "Repeat"}));
        std::vector<ClientRecord> listed;
        assert(store.ListActive(nullptr, 10, listed) && listed.size() == 2);
        assert(store.List(listed) && listed.size() == 2);
        assert(store.ReadRemoval(other, state) && state.found && !state.blocked && state.revision == 0);
    }
    assert(unlink(path.c_str()) == 0);
}

int main()
{
    ClientStore unopened;
    assert(unopened.ReservePort(20000) == PortReservation::Unavailable);
    char temporary[] = "/tmp/miga-v2-store-XXXXXX";
    const auto *directory = mkdtemp(temporary);
    assert(directory);
    const std::string path = std::string(directory) + "/clients.sqlite3";
    CheckLegacyRoles(path);
    ClientRecord record;
    record.id[0] = 1;
    record.secret[0] = 2;
    record.name = "test client";
    record.maxConnections = 0;
    ClientId request{};
    request[0] = 3;
    std::vector<uint8_t> fingerprint(32, 4);
    {
        ClientStore store;
        assert(store.Open(path));
        assert(store.Add(record));
        assert(!store.Add(record));
        ClientRecord loaded;
        assert(store.Get(record.id, loaded));
        assert(loaded.secret == record.secret && loaded.maxConnections == 0 && loaded.name == record.name);
        assert(store.Admit(record.id, request, fingerprint, 1, 2000, 1000, 1000, 1) == Admission::Accepted);
        assert(store.Admit(record.id, request, fingerprint, 1, 2000, 1000, 1000, 1) == Admission::Duplicate);
        assert(store.Admit(record.id, request, fingerprint, 2, 2000, 1000, 1000, 1) == Admission::Rejected);
        fingerprint[0] ^= 1;
        assert(store.Admit(record.id, request, fingerprint, 1, 2000, 1000, 1000, 1) == Admission::Rejected);
        fingerprint[0] ^= 1;
        ClientId future{};
        future[0] = 4;
        assert(store.Admit(record.id, future, fingerprint, 1, 2000, 1121, 1000, 1) == Admission::Rejected);
        assert(store.Admit(record.id, future, fingerprint, 1, 2000, 1000, 999, 1) == Admission::Rejected);
        assert(store.ReserveAddress(0x0a400002));
        assert(!store.ReserveAddress(0x0a400002));
        assert(store.ReservePort(20000) == PortReservation::Reserved);
        assert(store.ReservePort(20000) == PortReservation::Occupied);
        assert(store.Update(record.id, "renamed", 3));
    }
    {
        ClientStore store;
        assert(store.Open(path));
        assert(store.Admit(record.id, request, fingerprint, 1, 2000, 1000, 1000, 1) == Admission::Duplicate);
        ClientId different{};
        different[0] = 5;
        assert(store.Admit(record.id, different, fingerprint, 1, 2000, 1000, 900, 1) == Admission::Rejected);
        std::vector<uint32_t> addresses;
        std::vector<uint16_t> ports;
        assert(store.ReservedAddresses(addresses) && addresses == std::vector<uint32_t>{0x0a400002});
        assert(store.ReservedPorts(ports) && ports == std::vector<uint16_t>{20000});
        assert(store.ReleaseAddress(addresses[0]) && store.ReleasePort(ports[0]));
        assert(store.Revoke(record.id));
        assert(store.Admit(record.id, different, fingerprint, 1, 2000, 1000, 1000, 1) == Admission::Rejected);
        assert(!store.Update(record.id, "revoked", 1));
        std::vector<ClientRecord> clients;
        assert(store.List(clients) && clients.size() == 1 && clients[0].revoked);
    }
    struct stat permissions{};
    assert(stat(path.c_str(), &permissions) == 0 && (permissions.st_mode & 0077) == 0);
    assert(unlink(path.c_str()) == 0);
    const std::string capacityPath = std::string(directory) + "/capacity.sqlite3";
    {
        ClientStore store;
        assert(store.Open(capacityPath));
        assert(store.Add(record));
        for (uint32_t value = 0; value < 1024; ++value)
        {
            request[0] = static_cast<uint8_t>(value >> 8);
            request[1] = static_cast<uint8_t>(value);
            assert(store.Admit(record.id, request, fingerprint, 1, 2000, 2000, 2000, 1) == Admission::Accepted);
        }
        request[2] = 1;
        assert(store.Admit(record.id, request, fingerprint, 1, 2000, 2000, 2000, 1) == Admission::Unavailable);
        assert(store.Admit(record.id, request, fingerprint, 1, 2000, 2601, 2601, 1) == Admission::Accepted);
    }
    assert(unlink(capacityPath.c_str()) == 0);
    CheckInvitationRemoval(std::string(directory) + "/removal.sqlite3");
    assert(rmdir(directory) == 0);
    std::cout << "client_store_tests_passed" << std::endl;
}
