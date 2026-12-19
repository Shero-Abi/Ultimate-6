'use strict';
const el = id => document.getElementById(id);
const hud = el('hud');
const valid = (n, low, high) => Number.isInteger(n) && n >= low && n <= high;
let expiry;
window.addEventListener('message', ({data}) => {
  if (data?.type !== 'u6hud') return;
  clearTimeout(expiry);
  if (data.show !== true || !valid(data.id, 1, 4294967295)) {
    hud.hidden = true;
    return;
  }
  const limit = valid(data.limit, 2, 32) ? data.limit : null;
  const online = limit && valid(data.count, 1, limit);
  hud.classList.toggle('waiting', !online);
  el('count').textContent = online ? data.count : '–';
  el('limit').textContent = limit ? '/ ' + limit : '';
  el('ping').textContent = valid(data.ms, 0, 99999) ? data.ms : '–';
  const jitter = valid(data.jitter, 0, 99999);
  const loss = valid(data.loss, 0, 1000);
  el('quality').hidden = !jitter && !loss;
  el('jitter').textContent = jitter ? data.jitter + ' ms' : '–';
  el('loss').textContent = loss ? (data.loss / 10).toFixed(1) + '%' : '–';
  el('player').textContent = data.id;
  hud.hidden = false;
  expiry = setTimeout(() => { hud.hidden = true; }, 2500);
});
