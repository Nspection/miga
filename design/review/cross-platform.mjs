import assert from 'node:assert/strict';
globalThis.window = globalThis;
for(const name of ['tunnel','servers','routing','settings','exchange','model']) await import('../src/win1412/'+name+'.js');
await import('../android/src/model.js');
await import('../android/src/package-exchange.js');
const {win1412model:win,win1412exchange:x}=globalThis.MigaDesign;
const {model:android,packageExchange:y}=globalThis.Miga;
const s=win.createState('exchange-export-dark');
const payload=x.buildExportSelection(x.draftOf(s),x.allExportSelection(s)).text;
const incoming=y.decode(payload);
assert.equal(incoming.platform,'windows');
assert.equal(incoming.servers.length,JSON.parse(payload).servers.length);
assert.ok(incoming.servers.length);
const mobile=android.scenario('work').state.settings;
// UserPackageCodec.cs excludes RFC 5737 addresses from version 1.
const demo=y.encode(mobile,'DARK',{settings:false,routing:true,servers:mobile.profiles.map(p=>p.id),rules:[]});
assert.throws(()=>x.decodePackage(demo),/пакет MIGA/);
for(const settings of [false,true]){
  const sample=structuredClone(mobile);
  if(!settings) for(const p of sample.profiles) p.address='1.1.1.1'; // Parser input only. No connections.
  const plan=android.routePlan(sample);
  const [domain,server]=Object.entries(plan.domains)[0];
  const rules=[y.ruleKey({type:'domain',value:domain,server})];
  const ip=plan.ips[0];
  if(settings)rules.push(y.ruleKey({type:'ip',value:android.canonicalIp(ip.text),server:ip.owner}));
  const text=y.encode(sample,'DARK',{settings,routing:true,servers:mobile.profiles.map(p=>p.id),rules});
  const decoded=x.decodePackage(text);
  assert.equal(decoded.platform,'android');
  assert.equal(decoded.version,settings?2:1);
  assert.deepEqual(decoded.servers.find(r=>r.id===server).domains,[domain]);
  if(settings){
    assert.equal(decoded.settings.theme,'Dark');
    assert.equal(decoded.servers.find(r=>r.id===ip.owner).ipv4.length,1);
  }
  assert.equal(decoded.servers.length,mobile.profiles.length);
  for(const profile of sample.profiles) {
    const row=decoded.servers.find(r=>r.id===profile.id);
    assert.equal(row.host,profile.address);
    assert.deepEqual(row.ports,[profile.firstPort,profile.lastPort]);
  }
}
console.log('PASS Windows → Android and Android → Windows, miga-user, no credentials');
