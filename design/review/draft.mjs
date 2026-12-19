import assert from 'node:assert/strict';
for(const module of ['tunnel','servers','routing','settings','model']) await import('../src/win1412/'+module+'.js');
const {win1412model:N,win1412servers:S,win1412routing:R}=globalThis.MigaDesign;
const state=N.createState('servers-dark');
const profile=state.tunnel.profiles[0];
S.handleAction(state,'1412-sv-vpn-action',{dataset:{id:profile.id,act:'rename'}});
state.serversAdmin.modal.value='Другой сервер';
S.handleAction(state,'1412-sv-modal-submit',{dataset:{}});
assert.equal(N.windowTitle(state),'MIGA');
assert.equal(state.tunnel.persistedProfiles[0].name,'Другой сервер');
const list=state.routes.lists[0];
const initial=list.enabled;
for(const checked of [!initial,initial]){
  R.handleChange(state,{dataset:{change:'1412-rt-enabled',id:list.id},checked});
  assert.equal(list.enabled,checked);
}
assert.equal(profile.name,'Другой сервер');
assert.equal(N.windowTitle(state),'MIGA','Возврат флажка маршрута не должен отменять переименование');
