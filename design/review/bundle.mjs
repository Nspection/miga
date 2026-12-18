// Bundle only runtime assets. No source snapshots, user screenshots, logs or external dependencies.
import {readFileSync,writeFileSync} from 'node:fs';
const base=new URL('../', import.meta.url);
const read=name=>readFileSync(new URL(name,base),'utf8');
const icon='data:image/x-icon;base64,'+readFileSync(new URL('assets/windows/miga.ico',base)).toString('base64');
const frame=read('android/index.html').replaceAll('&','&amp;').replaceAll('"','&quot;').replaceAll('<','&lt;').replaceAll('>','&gt;');
const page=read('index.html')
  .replace(/<p class="host-note">Windows 1\.4\.12 и Android.*?<\/p>/,'<p class="host-note">Автономный макет MIGA 1.4.12. Выберите Windows или Android. Все данные и операции остаются локальными.</p>')
  .replace(/<link rel="stylesheet" href="([^"]+)">/g,(_,name)=>'<style>\n'+read(name)+'\n</style>')
  .replace(/<script src="([^"]+)"><\/script>/g,(_,name)=>'<script>\n'+read(name).replace(/<\/script/gi,'<\\/script')+'\n</script>')
  .replaceAll('assets/windows/miga.ico',icon)
  .replace('src="android/index.html"',()=> 'srcdoc="'+frame+'"');
writeFileSync(new URL('MIGA-1.4.12.html',base),page);
console.log('MIGA-1.4.12.html',Buffer.byteLength(page),'bytes');
