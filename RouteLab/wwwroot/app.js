const $ = id => document.getElementById(id);
const bridge = window.chrome?.webview;
const send = (action, values = {}) => bridge?.postMessage({ action, ...values });
const typeName = { place: '地点', route: '路线' };
const statusName = {
  disconnected: '未连接', cable: '请更换数据线', connecting: '连接中',
  select: '请选择设备', blocked: '连接未就绪', ready: '已就绪'
};
const providers = ['osm', 'grid', 'google', 'baidu'];
const defaultConfig = { googleKey: '', baiduKey: '', googleGcj: false };
let config = { ...defaultConfig };
let provider = 'osm';
try {
  Object.assign(config, JSON.parse(localStorage.getItem('mapConfig') || '{}'));
  const stored = localStorage.getItem('mapProvider');
  if (providers.includes(stored)) provider = stored;
} catch {}

let items = [], active = null, draft = null, history = [], editingPoint = -1;
let state = null, lastPosition = null, phoneState = 'disconnected', suspended = false, needsRestore = false;
let renameId = null, deleteItemId = null, requestNumber = 0, pending = null, isSeeking = false, toastTimer;

window.uiErrors = [];
window.addEventListener('error', event => {
  if (event.message) window.uiErrors.push(event.message);
});

function notice(message, error = false) {
  clearTimeout(toastTimer);
  const toast = $('toast');
  toast.textContent = message;
  toast.classList.toggle('error', error);
  toast.hidden = false;
  toastTimer = setTimeout(() => { toast.hidden = true; }, error ? 8000 : 4000);
}

const map = new MapView(addMapPoint, openPoint, movePoint, text => {
  $('mapStatus').textContent = text;
}, notice);
new ResizeObserver(() => {
  map.map?.invalidateSize?.({ pan: false });
  map.fit();
}).observe($('map'));

async function loadMap(value) {
  try {
    await map.load(value, config);
    provider = value;
    renderPosition();
  } catch (error) {
    notice(error.message, true);
    if (!map.map) {
      await map.load('grid', config);
      provider = 'grid';
      renderPosition();
    }
  }
}

function actionButton(label, action, id) {
  const button = document.createElement('button');
  button.className = 'button subtle small';
  button.type = 'button';
  button.textContent = label;
  button.dataset[action] = id;
  return button;
}

function renderItems() {
  $('emptyLibrary').hidden = items.length > 0;
  $('libraryExport').disabled = items.length === 0;
  const rows = document.createDocumentFragment();
  for (const item of items) {
    const row = document.createElement('li');
    row.className = 'item';
    row.classList.toggle('selected', item.id === active?.id);

    const select = document.createElement('button');
    select.type = 'button';
    select.className = 'item-select';
    select.dataset.select = item.id;
    select.setAttribute('aria-pressed', String(item.id === active?.id));
    const icon = document.createElement('span');
    icon.className = 'item-icon ' + item.kind;
    icon.setAttribute('aria-hidden', 'true');
    icon.textContent = item.kind === 'place' ? '⌖' : '↗';
    const copy = document.createElement('span');
    const title = document.createElement('strong');
    title.textContent = item.name;
    const detail = document.createElement('small');
    detail.textContent = item.kind === 'place' ? '地点' : '路线 · ' + item.count + ' 个点';
    copy.append(title, detail);
    select.append(icon, copy);
    const remove = actionButton('删除', 'deleteItem', item.id);
    remove.classList.add('danger-text');
    remove.setAttribute('aria-label', '删除' + typeName[item.kind] + ' ' + item.name);
    row.append(select, actionButton('重命名', 'rename', item.id), actionButton('编辑', 'edit', item.id), remove);
    rows.append(row);
  }
  $('items').replaceChildren(rows);
}

function syncLibrary(message) {
  const previous = active;
  items = message.items;
  active = message.active;
  renderItems();
  if (draft) return;
  const changed = previous?.id !== active?.id ||
    JSON.stringify(previous?.route.points) !== JSON.stringify(active?.route.points);
  if (changed) showGeometry(true);
}

function showGeometry(fit = false) {
  const displayed = draft?.route.points ?? active?.route.points ?? [];
  map.setRoute(displayed);
  if (fit && displayed.length) map.fit();
  renderPosition();
}

function openEditor(kind, item = null) {
  if (draft) return;
  send('pause');
  draft = {
    id: item?.id, kind,
    route: item ? structuredClone(item.route) : {
      version: 1, name: '新建' + typeName[kind], speedKmh: 6, loop: false, points: []
    }
  };
  history = [];
  $('editorTitle').textContent = (item ? '编辑' : '新建') + typeName[kind];
  $('editName').value = draft.route.name;
  $('editSpeed').value = draft.route.speedKmh;
  $('editLoop').checked = draft.route.loop;
  $('draftOptions').hidden = kind !== 'route';
  for (const id of ['reverse', 'closeRoute']) $(id).hidden = kind !== 'route';
  $('libraryView').hidden = true;
  $('editor').hidden = false;
  $('player').hidden = true;
  $('drawMode').hidden = $('panMode').hidden = $('mapHint').hidden = false;
  setEditMode(true);
  renderDraft(true);
  $('editName').focus();
  $('editName').select();
}

function closeEditor() {
  draft = null;
  history = [];
  $('editor').hidden = true;
  $('libraryView').hidden = false;
  $('drawMode').hidden = $('panMode').hidden = $('mapHint').hidden = true;
  setEditMode(false);
  showGeometry(true);
  renderPlayer();
}

function setEditMode(enabled) {
  map.setEditing(enabled);
  $('drawMode').setAttribute('aria-pressed', String(enabled));
  $('panMode').setAttribute('aria-pressed', String(!enabled));
  $('mapHint').textContent = !enabled ? '拖动地图浏览' :
    draft?.kind === 'place' ? '点击地图选定地点，也可以输入经纬度' : '点击地图添加途经点，拖动标记调整位置';
}

function changePoints(change, fit = false) {
  if (!draft || pending) return;
  history.push(structuredClone(draft.route.points));
  if (history.length > 40) history.shift();
  change(draft.route.points);
  renderDraft(fit);
}

function renderDraft(fit) {
  const points = draft.route.points;
  $('addCoordinate').textContent = draft.kind === 'place' && points.length ? '修改坐标' : '添加坐标';
  $('undo').disabled = history.length === 0;
  $('reverse').disabled = $('closeRoute').disabled = points.length < 2;
  $('saveEdit').disabled = points.length === 0;
  showGeometry(fit);
  if (!points.length) {
    const empty = document.createElement('p');
    empty.className = 'muted';
    empty.textContent = '在地图上选点，或输入坐标。';
    $('pointList').replaceChildren(empty);
    return;
  }

  $('pointList').replaceChildren(...points.map((point, index) => {
    const row = document.createElement('div');
    row.className = 'point-row';
    const copy = document.createElement('button');
    copy.className = 'point-text';
    copy.type = 'button';
    copy.dataset.pointEdit = index;
    const name = document.createElement('strong');
    name.textContent = (index + 1) + '. ' + point.name;
    const detail = document.createElement('small');
    detail.textContent = point.lat.toFixed(5) + ', ' + point.lng.toFixed(5) +
      (point.waitSeconds ? ' · 停留 ' + point.waitSeconds + ' 秒' : '');
    copy.append(name, detail);
    row.append(copy);
    if (draft.kind === 'route') {
      const up = actionButton('↑', 'pointUp', index);
      const down = actionButton('↓', 'pointDown', index);
      up.disabled = index === 0;
      down.disabled = index === points.length - 1;
      up.setAttribute('aria-label', '上移途经点');
      down.setAttribute('aria-label', '下移途经点');
      row.append(up, down);
    }
    const remove = actionButton('×', 'pointDelete', index);
    remove.setAttribute('aria-label', '移除坐标');
    row.append(remove);
    return row;
  }));
}

function addMapPoint(point) {
  if (!draft) return;
  if (draft.kind === 'route' && draft.route.points.length >= 5000) {
    notice('路线最多支持 5000 个点。', true);
    return;
  }
  const coordinate = { lat: point.lat, lng: ((point.lng + 180) % 360 + 360) % 360 - 180, waitSeconds: 0 };
  if (Math.abs(coordinate.lat) > 85) {
    notice('纬度范围为 −85° 到 85°。', true);
    return;
  }
  changePoints(points => {
    if (draft.kind === 'place') points.splice(0, points.length, { ...coordinate, name: '地点' });
    else points.push({ ...coordinate, name: '途经点 ' + (points.length + 1) });
  });
}

function movePoint(index, point) {
  changePoints(points => {
    points[index].lat = Math.max(-85, Math.min(85, point.lat));
    points[index].lng = ((point.lng + 180) % 360 + 360) % 360 - 180;
  });
}

function openPoint(index = -1) {
  if (!draft || pending) return;
  const place = draft.kind === 'place';
  editingPoint = place && draft.route.points.length ? 0 : index;
  const point = draft.route.points[editingPoint];
  $('coordinateTitle').textContent = place ? '地点坐标' : point ? '编辑途经点' : '添加途经点';
  $('pointNameLabel').hidden = $('pointWaitLabel').hidden = place;
  $('pointName').value = point?.name ?? (place ? '地点' : '途经点 ' + (draft.route.points.length + 1));
  $('pointLat').value = point?.lat ?? '';
  $('pointLng').value = point?.lng ?? '';
  $('pointWait').value = point?.waitSeconds ?? 0;
  $('coordinateDialog').showModal();
}

function commit(action, values, button) {
  if (pending) return;
  const request = ++requestNumber;
  pending = { action, request, button };
  button.disabled = true;
  send(action, { ...values, request });
}

function setMenu(open) {
  $('addMenu').hidden = !open;
  $('addItem').setAttribute('aria-expanded', String(open));
}

$('addItem').onclick = () => {
  const open = $('addMenu').hidden;
  setMenu(open);
  if (open) $('addMenu').querySelector('button').focus();
};
document.addEventListener('click', event => {
  if (!event.target.closest('.add-wrap')) setMenu(false);
});
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && !$('addMenu').hidden) {
    setMenu(false);
    $('addItem').focus();
  }
});
$('addMenu').onclick = event => {
  const button = event.target.closest('button');
  if (!button) return;
  setMenu(false);
  if (button.dataset.new) openEditor(button.dataset.new);
  if (button.dataset.import) {
    const kind = button.dataset.import === 'batch' ? null : button.dataset.import;
    send('import', { kind });
  }
};
$('items').onclick = event => {
  const button = event.target.closest('button');
  if (!button) return;
  const { select, rename, edit, deleteItem } = button.dataset;
  if (select) send('select', { id: select });
  if (edit) send('openEditor', { id: edit });
  if (rename) {
    renameId = rename;
    $('renameName').value = items.find(item => item.id === rename).name;
    $('renameDialog').showModal();
    $('renameName').select();
  }
  if (deleteItem) {
    const item = items.find(entry => entry.id === deleteItem);
    deleteItemId = item.id;
    $('deleteItemName').textContent = item.name;
    $('deleteItemTitle').textContent = $('deleteItemConfirm').textContent = '删除' + typeName[item.kind];
    $('deleteItemDialog').showModal();
  }
};
$('renameForm').onsubmit = event => {
  event.preventDefault();
  const name = $('renameName').value.trim();
  if (!name) return notice('请输入名称。', true);
  commit('rename', { id: renameId, name }, $('renameSave'));
};
$('deleteItemForm').onsubmit = event => {
  event.preventDefault();
  commit('deleteItem', { id: deleteItemId }, $('deleteItemConfirm'));
};
$('editorForm').onsubmit = event => {
  event.preventDefault();
  const name = $('editName').value.trim();
  if (!name) return notice('请输入名称。', true);
  const route = {
    ...draft.route, name, speedKmh: Number($('editSpeed').value), loop: $('editLoop').checked
  };
  commit('saveItem', { id: draft.id, kind: draft.kind, route }, $('saveEdit'));
};
$('cancelEdit').onclick = () => { if (!pending) closeEditor(); };
$('coordinateForm').onsubmit = event => {
  event.preventDefault();
  const point = {
    name: $('pointName').value.trim() || '途经点',
    lat: $('pointLat').valueAsNumber, lng: $('pointLng').valueAsNumber,
    waitSeconds: Number($('pointWait').value)
  };
  if (editingPoint < 0 && draft.route.points.length >= 5000) return notice('路线最多支持 5000 个点。', true);
  changePoints(points => {
    if (editingPoint < 0) points.push(point);
    else points[editingPoint] = point;
  }, true);
  $('coordinateDialog').close();
};
$('pointList').onclick = event => {
  const button = event.target.closest('button');
  if (!button) return;
  const { pointEdit, pointUp, pointDown, pointDelete } = button.dataset;
  if (pointEdit !== undefined) openPoint(Number(pointEdit));
  if (pointDelete !== undefined) changePoints(points => points.splice(Number(pointDelete), 1));
  if (pointUp !== undefined || pointDown !== undefined) {
    const index = Number(pointUp ?? pointDown);
    const target = index + (pointUp !== undefined ? -1 : 1);
    changePoints(points => { [points[index], points[target]] = [points[target], points[index]]; });
  }
};
$('addCoordinate').onclick = () => openPoint();
$('drawMode').onclick = () => setEditMode(true);
$('panMode').onclick = () => setEditMode(false);
$('reverse').onclick = () => changePoints(points => points.reverse());
$('undo').onclick = () => {
  if (!pending && history.length) {
    draft.route.points = history.pop();
    renderDraft(false);
  }
};
$('closeRoute').onclick = () => {
  const first = draft.route.points[0], last = draft.route.points.at(-1);
  if (first.lat === last.lat && first.lng === last.lng) return notice('路线已经闭合。');
  if (draft.route.points.length >= 5000) return notice('路线最多支持 5000 个点。', true);
  changePoints(points => points.push({ ...first, name: '返回起点', waitSeconds: 0 }));
};

function time(seconds) {
  const total = Math.round(seconds);
  return [Math.floor(total / 60), total % 60].map(value => String(value).padStart(2, '0')).join(':');
}

function renderPlayer() {
  $('player').hidden = Boolean(draft) || active?.kind !== 'route';
  if (!state || $('player').hidden) return;
  const running = state.status === 'running';
  $('play').hidden = running;
  $('pause').hidden = !running;
  $('play').disabled = state.totalDistance < .1;
  $('playStatus').textContent = running && state.waitRemaining > .05
    ? '停留 ' + Math.ceil(state.waitRemaining) + ' 秒'
    : { ready: '待播放', running: '播放中', paused: '已暂停', finished: '已到达终点' }[state.status];
  $('elapsed').textContent = time(state.elapsed);
  $('distance').textContent = (state.distance / 1000).toFixed(2) + ' / ' + (state.totalDistance / 1000).toFixed(2) + ' km';
  $('seek').disabled = state.totalDistance < .1;
  if (!isSeeking) $('seek').value = Math.round(state.progress * 1000);
  if (document.activeElement !== $('speed')) $('speed').value = state.speedKmh;
  $('loop').checked = state.loop;
}

function renderPosition() {
  const visible = lastPosition ?? (draft ? null : state);
  const position = visible?.position;
  $('positionCard').hidden = !position && !draft;
  $('positionChip').hidden = !position;
  $('positionChip').textContent = position ? position.latitude.toFixed(6) + '°, ' + position.longitude.toFixed(6) + '°' : '';
  $('positionLabel').textContent = lastPosition ? '已发送到 iPhone' :
    draft ? '编辑预览' :
    !position ? '' : suspended ? '已停止发送 · 位置预览' : '位置预览';
  map.setPosition(position ? { ...visible, preview: !lastPosition } : null,
    !draft && visible?.status === 'running' && $('follow').checked);
  const ready = phoneState === 'ready';
  $('phoneRestore').hidden = !ready || suspended || !needsRestore;
  $('phoneResume').hidden = !ready || !suspended || !active || needsRestore;
}

function renderPhone(message) {
  const { status, devices, device } = message;
  phoneState = status.state;
  $('phoneStatus').dataset.state = phoneState;
  $('phoneStatus').textContent = statusName[phoneState];
  $('phoneStatus').title = status.detail ?? '';
  $('phoneModel').hidden = !status.model;
  $('modelName').textContent = status.model?.name ?? '';
  $('modelCode').textContent = status.model?.code ?? '';
  $('modelName').title = status.model ? 'iOS ' + status.model.version : '';
  const selector = $('phoneDevices');
  selector.hidden = devices.length < 2;
  selector.replaceChildren(new Option('选择 iPhone…', ''), ...devices.map((value, index) =>
    new Option('设备 ' + (index + 1) + ' · ' + value.slice(-4), value)));
  selector.value = devices.includes(device) ? device : '';
  renderPosition();
}

$('phoneDevices').onchange = () => send('phoneSelect', { device: $('phoneDevices').value });
$('phoneRestore').onclick = () => send('phoneRestore');
$('phoneResume').onclick = () => send('phoneResume');
for (const action of ['play', 'pause', 'reset']) $(action).onclick = () => send(action);
$('speed').onchange = () => {
  const value = $('speed').valueAsNumber;
  if (value >= .1 && value <= 300) send('speed', { value });
  else {
    $('speed').value = state.speedKmh;
    notice('速度范围为 0.1–300 km/h。', true);
  }
};
$('loop').onchange = () => send('loop', { value: $('loop').checked });
$('seek').oninput = () => { isSeeking = true; };
$('seek').onchange = () => {
  send('seek', { value: $('seek').valueAsNumber / 1000 });
  isSeeking = false;
};
$('seek').onblur = () => { isSeeking = false; };

for (const button of document.querySelectorAll('[data-close]')) {
  button.onclick = () => $(button.dataset.close).close();
}
function exportChoices() {
  return [...$('exportItems').querySelectorAll('input')];
}

function updateExport() {
  const choices = exportChoices();
  const count = choices.filter(choice => choice.checked).length;
  $('exportAll').checked = count === choices.length && count > 0;
  $('exportAll').indeterminate = count > 0 && count < choices.length;
  document.querySelector('[data-export="gpx"]').disabled = count !== 1;
  document.querySelector('[data-export="json"]').disabled = count === 0;
  $('exportHint').textContent = count > 1
    ? '已选 ' + count + ' 项，可合并为一个 JSON 文件。'
    : count === 1 ? '已选 1 项，可导出为 GPX 或 JSON。' : '请选择要导出的条目。';
}

function openExport() {
  if (!items.length) return;
  const rows = document.createDocumentFragment();
  for (const item of items) {
    const label = document.createElement('label');
    label.className = 'export-option';
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.value = item.id;
    input.checked = item.id === active?.id;
    const name = document.createElement('span');
    name.textContent = item.name;
    const type = document.createElement('small');
    type.className = 'muted';
    type.textContent = typeName[item.kind];
    label.append(input, name, type);
    rows.append(label);
  }
  $('exportItems').replaceChildren(rows);
  updateExport();
  $('exportDialog').showModal();
}

$('export').onclick = $('libraryExport').onclick = openExport;
$('exportAll').onchange = () => {
  for (const choice of exportChoices()) choice.checked = $('exportAll').checked;
  updateExport();
};
$('exportItems').onchange = updateExport;
for (const button of document.querySelectorAll('[data-export]')) {
  button.onclick = () => {
    const ids = exportChoices().filter(choice => choice.checked).map(choice => choice.value);
    $('exportDialog').close();
    send('export', { format: button.dataset.export, ids });
  };
}

function mapFields() {
  const selected = $('provider').value;
  $('googleKeyLabel').hidden = $('googleGcjLabel').hidden = selected !== 'google';
  $('baiduKeyLabel').hidden = selected !== 'baidu';
}
$('provider').onchange = mapFields;
$('settings').onclick = () => {
  $('provider').value = provider;
  $('googleKey').value = config.googleKey;
  $('baiduKey').value = config.baiduKey;
  $('googleGcj').checked = config.googleGcj;
  mapFields();
  $('settingsDialog').showModal();
};
$('mapSettings').onsubmit = async event => {
  event.preventDefault();
  config = {
    googleKey: $('googleKey').value.trim(), baiduKey: $('baiduKey').value.trim(),
    googleGcj: $('googleGcj').checked
  };
  $('settingsDialog').close();
  await loadMap($('provider').value);
  localStorage.setItem('mapProvider', provider);
  localStorage.setItem('mapConfig', JSON.stringify(config));
};
window.gm_authFailure = () => notice('Google 地图验证失败，请检查 API Key。', true);

bridge?.addEventListener('message', ({ data: message }) => {
  switch (message.type) {
    case 'library': syncLibrary(message); break;
    case 'edit': openEditor(message.item.kind, message.item); break;
    case 'state':
      state = message.state;
      lastPosition = message.sent;
      suspended = message.suspended;
      needsRestore = message.needsRestore;
      renderPosition();
      renderPlayer();
      break;
    case 'phone': renderPhone(message); break;
    case 'saved':
      if (pending?.request !== message.request) break;
      pending.button.disabled = false;
      if (pending.action === 'rename') $('renameDialog').close();
      else if (pending.action === 'deleteItem') $('deleteItemDialog').close();
      else closeEditor();
      pending = null;
      break;
    case 'notice':
      if (message.error && pending) {
        pending.button.disabled = false;
        pending = null;
      }
      notice(message.message, message.error);
      break;
  }
});

send('ready');
loadMap(provider).then(() => { window.appReady = true; });
