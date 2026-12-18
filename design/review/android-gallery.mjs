import {readFileSync,writeFileSync} from 'node:fs';
const base=new URL('../',import.meta.url);
const data=JSON.parse(readFileSync(new URL('verification/1.4.12/emulator/metrics.json',base)));
if(!data.Complete||data.ComparedPairs!==24) throw Error('Требуются все 24 пары');
const labels={tunnel:'Туннель',servers:'Серверы',routes:'Маршруты',transfer:'Импорт',invite:'Приглашение',settings:'Настройки',connection:'Параметры соединения',diagnostics:'Диагностика',update:'Обновления',admin:'Администрирование',export:'Экспорт','invite-text':'Ввод приглашения'};
const html=`<!doctype html><html lang="ru"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>MIGA · Сверка Android 1.4.12</title>
<style>
*{box-sizing:border-box}body{font:16px/1.45 system-ui;margin:0;background:#10151e;color:#eff6ff}main{max-width:1020px;margin:auto;display:grid;grid-template-columns:1fr 1fr;gap:32px;padding:24px}section{align-self:center}h1{font-size:30px;line-height:1.2;margin:12px 0 24px}small,p{color:#b1c0d5}label{display:block;margin:14px 0}select,button{color:inherit;background:#1d2a3b;border:1px solid #485973;border-radius:9px;padding:10px;font:inherit}select{width:100%}button{cursor:pointer}button:hover{border-color:#7bceff}input{width:100%;accent-color:#62caff}strong{color:#77ceff}figure{margin:0;position:relative;aspect-ratio:1080/2220;width:min(100%,44vh);align-self:center;justify-self:center;outline:1px solid #52627a;--x:50%}img{position:absolute;width:100%;height:100%}#apk{clip-path:inset(0 calc(100% - var(--x)) 0 0)}figure:after{content:'';position:absolute;height:100%;left:var(--x);width:1px;background:#00b5ff;pointer-events:none}#stat{min-height:48px}a{color:#89cffa}@media(max-width:700px){main{display:flex;flex-direction:column;padding:14px;gap:15px}figure{order:-1;width:min(100%,28vh)}h1{font-size:20px;margin:2px}label{margin:5px 0}small{font-size:12px}}
</style>
<main><section><small>MIGA Android · 1.4.12-qa (43) · Pixel 5 · API 34</small>
<h1>Сравнение с APK</h1>
<label>Экран<select id="screen">${Object.entries(labels).map(([k,v])=>'<option value="'+k+'">'+v+'</option>').join('')}</select></label>
<label>Тема<select id="theme"><option value="light">Светлая</option><option value="dark">Тёмная</option></select></label>
<label>Слева APK, справа макет<input type="range" id="split" value="50" min="0" max="100" aria-label="Доля снимка APK"></label>
<button data-x="100">APK</button> <button data-x="50">Пополам</button> <button data-x="0">Макет</button>
<p id="stat" aria-live="polite"></p>
<small>Сравниваются пиксели области приложения 1080 × ${data.ComparedHeight}. Из расчёта исключены системные полосы сверху и снизу. Порог в 8 единиц применяется к каждому каналу RGB. Время проверки обновлений меняется между запусками. <a href="verification/1.4.12/emulator/metrics.json">Все измерения</a></small>
</section><figure><img id="mock" alt="Макет Android"><img id="apk" alt="Эмулятор Android"></figure></main>
<script>
const rows=${JSON.stringify(data.Metrics)}, q=id=>document.getElementById(id);
function show(){const t=q('theme').value,s=q('screen').value,m=rows.find(r=>r.Scene===s&&r.Theme===t),suffix=t+'/'+s+'.png';
q('apk').src='verification/1.4.12/emulator/'+suffix;q('mock').src='android/verification/emulator/'+suffix;
q('stat').innerHTML='<strong>'+m.Within8Percent.toFixed(2).replace('.',',')+'% пикселей</strong> в пределах порога ±8.<br>Среднее отклонение '+m.MaeRGB.toFixed(2).replace('.',',')+' из 255.'}
function split(x){q('split').value=x;document.querySelector('figure').style.setProperty('--x',x+'%')}
q('split').oninput=e=>split(e.target.value);document.querySelectorAll('button').forEach(b=>b.onclick=()=>split(b.dataset.x));q('screen').onchange=q('theme').onchange=show;show();
</script></html>`;
writeFileSync(new URL('ANDROID_COMPARISON.html',base),html);

