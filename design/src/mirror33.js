// Shared local prototype. Example inventory and faults live only in the design.
(() => {
  const saved = new Map();
  let lab;
  try { lab = parent.document.getElementById('fault33'); } catch { /* standalone embed */ }
  const fin = 'vps-fi';
  const choices = new Map([[fin,'Finland · 192.0.2.12'],['vps-de','Germany · 198.51.100.7']]);
  const label = id => choices.get(id) || '';
  const fault = () => lab?.value || 'ok';
  class MirrorPicker extends HTMLElement {
    connectedCallback() {
      this.mode = this.getAttribute('mode');
      const target = this.getAttribute('target');
      this.key = this.mode + ':' + target;
      this.choice = saved.get(this.key) || (this.mode === 'device' && fault() === 'ok' && saved.get('admin:' + target)) || '';
      if (this.shadowRoot) this.shadowRoot.replaceChildren();
      else this.attachShadow({mode:'open'});
      const root = this.shadowRoot;
      root.innerHTML = `<style>
        :host{display:block;margin:10px 0 4px;font:normal 14px/1.4 "Segoe UI",Roboto,sans-serif;--accent:var(--w-accent,var(--primary,#4085dd))}
        [hidden]{display:none!important}*{box-sizing:border-box}
        button,input{color:inherit;font:inherit;background:none;border:0;cursor:pointer}
        #row{display:flex;align-items:center;gap:10px;height:44px}
        #toggle{display:flex;align-items:center;height:44px;padding:0}
        #panel{min-width:0;flex:1}
        #caption{cursor:pointer}
        #actions{display:flex;align-items:center;gap:8px;justify-content:space-between}
        :host([mode=edit]) #actions{min-height:36px}
        #toggle:after{content:"";flex:none;width:40px;height:22px;border-radius:14px;background:radial-gradient(circle at 11px,currentColor 6px,transparent 7px),color-mix(in srgb,currentColor 16%,transparent);box-shadow:inset 0 0 0 1px currentColor}
        #toggle[aria-checked=true]:after{background:radial-gradient(circle at 29px,white 7px,transparent 8px),var(--accent);box-shadow:none}
        input{font-size:13px;width:100%;border:1px solid color-mix(in srgb,currentColor 38%,transparent);border-radius:7px;padding:9px 26px 9px 10px;cursor:text}
        input::placeholder{color:inherit;opacity:.72}
        label{position:relative;display:block;margin:5px 0}
        label:after{content:"⌄";position:absolute;right:10px;top:5px;pointer-events:none}
        #list{position:fixed;inset:auto;margin:0;padding:4px;border-radius:7px;color:inherit;
          background:var(--w-bg,var(--surface,#fff));border:1px solid color-mix(in srgb,currentColor 24%,transparent);
          box-shadow:0 5px 15px #0003;overflow:auto;font-size:13px;white-space:normal;overflow-wrap:anywhere}
        #list button{display:block;padding:9px 6px;text-align:left;width:100%}
        button:hover{background:color-mix(in srgb,currentColor 8%,transparent)}
         #apply{flex:none;color:var(--accent);font-weight:600;padding:8px 0}
        #message:empty{display:none}
        dialog{position:fixed;inset:auto;margin:0;transform:translate(-50%,-50%);padding:18px;
          background:var(--w-bg,var(--surface,#fff));color:inherit;border:1px solid color-mix(in srgb,currentColor 18%,transparent);border-radius:14px}
        dialog::backdrop{background:#0007}
        dialog strong{font-size:17px}
        dialog footer{display:flex;justify-content:flex-end;gap:6px;flex-wrap:wrap}
        dialog button{padding:9px 10px;color:var(--accent);font-weight:600;border-radius:8px}
        dialog #confirm{background:var(--w-site-button,var(--primary,#116ebc));color:var(--w-text,white)}
        #message{font-size:13px;margin-top:4px;white-space:normal}
        [role=alert]{color:var(--w-error,var(--error,#cd5050))}
      </style>
      <div id="caption">Использовать зеркало</div>
      <div id="row"><button id="toggle" type="button" role="switch" aria-labelledby="caption"></button>
      <div id="panel"><label><input type="text" autocomplete="off" aria-label="Имя или IP зеркала" placeholder="Имя или IP сервера"></label><div id="list" popover="manual"></div></div></div>
      <div id="actions"><div id="message" role="status"></div><button type="button" id="apply" hidden></button></div>
      <dialog aria-labelledby="title"><strong id="title">Переподключиться?</strong><p id="details"></p>
        <footer><button type="button" id="cancel">Отмена</button><button type="button" id="confirm">Переподключиться</button></footer>
      </dialog>`;
      const get = id => root.getElementById(id);
      const toggle = get('toggle'), input = root.querySelector('input'), list = get('list'), apply = get('apply');
      this.enabled = !!this.choice;
      this.message = (text='', error=false) => {
        get('message').textContent = text;
        get('message').role = error ? 'alert' : 'status';
      };
      const closeList = () => { if (list.matches(':popover-open')) list.hidePopover(); };
      const position = () => {
        if (!list.matches(':popover-open')) return;
        const box = input.getBoundingClientRect();
        const frame = this.closest('[data-testid=app-frame]').getBoundingClientRect();
        const above = box.top - Math.max(0,frame.top) - 6;
        const below = Math.min(innerHeight,frame.bottom) - box.bottom - 6;
        const up = below < 115 && above > below;
        const width = Math.min(Math.max(210,box.width),frame.width-16);
        Object.assign(list.style,{width:width+'px',maxHeight:Math.max(0,up?above:below)+'px',
          left:Math.max(frame.left+8,box.right-width)+'px',
          top:up?'auto':box.bottom+4+'px',bottom:up?innerHeight-box.top+4+'px':'auto'});
      };
      const listeners = new AbortController();
      this.cleanup = () => listeners.abort();
      for (const type of ['scroll','resize']) window.addEventListener(type,position,{capture:true,signal:listeners.signal});
      document.addEventListener('pointerdown',e=>{
        if (!e.composedPath().includes(list) && !e.composedPath().includes(input)) {
          closeList();
          if (admin) input.value = label(this.choice);
        }
      },{capture:true,signal:listeners.signal});
      const options = () => {
        list.replaceChildren();
        const query = input.value === label(this.choice) ? '' : input.value.trim().toLowerCase();
        const available = fault() === 'none' ? [] : [...choices.keys()].filter(c => (window.access37?.localMirrorAllowed(c,this) ?? true) && label(c).toLowerCase().includes(query)
          && !(c === fin && ['removed','old'].includes(fault())));
        for (const id of available) {
          const row = document.createElement('button');
          row.type = 'button';
          row.textContent = label(id);
          row.onclick = () => choose(id);
          list.append(row);
        }
        if (!available.length) list.textContent = fault() === 'none' ? 'Нет подходящих серверов' : 'Ничего не найдено';
        if (!list.matches(':popover-open')) list.showPopover();
        position();
      };
      const update = () => {
        toggle.setAttribute('aria-checked',this.enabled);
        get('panel').hidden = !this.enabled;
        input.value = label(this.choice);
        closeList();
        this.message();
        apply.hidden = this.mode !== 'edit' || (!this.enabled && !saved.get(this.key));
        apply.textContent = 'Сохранить';
        if (this.enabled && !this.choice && fault() === 'none') options();
      };
      get('caption').onclick = () => toggle.click();
      const admin = this.mode === 'admin';
      const dialog = root.querySelector('dialog');
      const commit = () => {
        input.value = label(this.choice);
        if (!this.check()) { apply.hidden = false; apply.textContent = 'Повторить'; return; }
        saved.set(this.key,this.choice);
        update();
        this.dispatchEvent(new CustomEvent('mirror-applied',{detail:this.choice}));
        document.querySelector('[data-device=retry]')?.click();
      };
      const choose = id => {
        closeList();
        if (!admin) { this.choice = id; update(); return; }
        const old = saved.get(this.key);
        if (old === id) { this.choice = old; update(); return; }
        if (!old) { this.choice = id; commit(); return; }
        const frame = this.closest('[data-testid=app-frame]').getBoundingClientRect();
        get('details').textContent = 'Сменить зеркало с ' + label(old) + ' на ' + label(id) + '?';
        Object.assign(dialog.style,{width:Math.min(frame.width-28,355)+'px',
          left:frame.left+frame.width/2+'px',top:frame.top+frame.height/2+'px'});
        get('confirm').onclick = () => { dialog.close(); this.choice = id; commit(); };
        const cancel = () => { dialog.close(); this.choice = old; update(); };
        get('cancel').onclick = cancel;
        dialog.oncancel = cancel;
        dialog.showModal();
      };
      toggle.onclick = () => {
        this.enabled = !this.enabled;
        this.choice = '';
        if (admin && !this.enabled && saved.get(this.key)) commit();
        else update();
      };
      input.onfocus = input.onclick = options;
      input.oninput = () => { if (!admin) this.choice = ''; options(); };
      input.onkeydown = e => {
        if (e.key === 'Enter' && list.matches(':popover-open')) { e.preventDefault(); list.querySelector('button')?.click(); }
        if (e.key === 'Escape') { e.stopPropagation(); closeList(); input.value = label(this.choice); }
      };
      this.check = () => {
        if (!this.enabled) return true;
        const problem = !this.choice ? 'Выберите зеркало.' :
          this.choice === fin && ({removed:'Зеркало Finland удалено.',old:'Finland не поддерживает подключение через зеркало.'})[fault()];
        if (problem || fault() === 'none') { this.message(problem || 'Нет подходящих серверов.',true); return false; }
        if (fault() === 'offline' && !this.failed) {
          this.failed = true;
          this.message('Зеркало ' + label(this.choice).split(' · ')[0] + ' не отвечает. Выберите другое или повторите попытку.',true);
          apply.hidden = false;
          apply.textContent = 'Повторить';
          return false;
        }
        return true;
      };
      apply.onclick = () => {
        if (admin) { commit(); return; }
        if (this.retry?.isConnected) { this.retry.click(); return; }
        if (!this.check()) return;
        saved.set(this.key,this.choice);
        apply.hidden = true;
        this.message('Сохранено без замены приглашения');
      };
      this.update = update;
      this.remember37 = id => {
        this.choice = id;
        this.enabled = !!id;
        saved.set(this.key,id);
        update();
      };
      update();
    }
    disconnectedCallback() { this.cleanup?.(); }
  }
  customElements.define('mirror-picker',MirrorPicker);
  document.addEventListener('click', e => {
    const btn = e.target.closest('[data-device=save],[data-testid=sv-admin-save],[data-act=ownerAddConfirm],[data-action="1412-sv-add-method"],[data-action="1412-sv-invite-source"],[data-act=openImportText],[data-act=openFilePicker],[data-act=scanQrStart],[data-act=newOwnerServerFromInvite]');
    if (!btn) return;
    const mode = btn.dataset.device ? 'device' : btn.matches('[data-testid=sv-admin-save],[data-act=ownerAddConfirm]') ? 'owner' : 'add';
    const picker = document.querySelector('mirror-picker[mode='+mode+']') || (mode === 'add' && document.querySelector('mirror-picker[mode=edit]'));
    if (picker?.hasAttribute('defer-check') && btn.matches('[data-act=openImportText],[data-act=openFilePicker],[data-act=scanQrStart]')) return;
    if (picker && !picker.check()) { picker.retry = btn; e.stopImmediatePropagation(); e.preventDefault(); }
  },true);
})();
