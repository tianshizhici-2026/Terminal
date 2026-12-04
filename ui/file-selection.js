export function setupFileSelection({current, directory, call, report, enqueue, upload}) {
  const panel = document.getElementById('files');
  const dl = document.createElement('button');
  dl.id = 'download-selected'; dl.hidden = true;
  panel.querySelector('#mkdir').after(dl);
  let visible = [], selected = new Set(), rangeStart = null, scope, gesture, suppressClick = false, dragSession = null;
  const active = () => current()?.state === 'connected' && scope === JSON.stringify([current().id,directory()]);
  function paint() {
    dl.hidden = selected.size === 0;
    dl.textContent = '↓ 下载 (' + selected.size + ')';
    for (const row of panel.querySelectorAll('.file-row')) {
      const on = selected.has(row.dataset.path);
      row.classList.toggle('file-selected', on);
      row.querySelector('.file-open')?.setAttribute('aria-pressed', String(on));
    }
  }
  function cancelPress() {
    if (gesture) {
      clearTimeout(gesture.timer);
      gesture.row.classList.remove('drag-ready','drag-armed');
      if (gesture.row.hasPointerCapture(gesture.pointer)) gesture.row.releasePointerCapture(gesture.pointer);
      gesture = null;
    }
  }
  function clear() { selected.clear(); rangeStart = null; paint(); }
  function list(id, path, entries) {
    cancelPress();
    const next = JSON.stringify([id,path]);
    if (scope !== next) { selected.clear(); rangeStart = null; }
    scope = next; visible = entries;
    selected = new Set(entries.map(e=>e.path).filter(path=>selected.has(path)));
    if (!selected.has(rangeStart)) rangeStart = null;
    paint();
  }
  function select(entry, e) {
    if (rangeStart !== null && (e.shiftKey || !e.ctrlKey)) {
      const from = visible.findIndex(x=>x.path===rangeStart);
      const to = visible.indexOf(entry);
      for (const x of visible.slice(Math.min(from,to),Math.max(from,to)+1)) selected.add(x.path);
      rangeStart = null;
    } else if (e.shiftKey) {
      if (!e.ctrlKey) selected.clear();
      selected.add(entry.path);
      rangeStart = entry.path;
    } else {
      rangeStart = null;
      if (selected.has(entry.path)) selected.delete(entry.path); else selected.add(entry.path);
    }
    paint();
  }
  function context(entry) {
    rangeStart = null;
    if (!selected.has(entry.path)) clear();
  }
  async function downloadItems(items, op) {
    const s = current(), id = s?.id;
    if (!active() || !items.length) return;
    try {
      const destinations = await call('sftp',{id,op,paths:items.map(e=>e.path)});
      if (!destinations) return;
      for (let i=0;i<items.length;i++) {
        if (s.id !== id || s.state !== 'connected') break;
        await enqueue(s,{path:items[i].path,directory:items[i].directory?'yes':undefined,destination:destinations[i]});
      }
    } catch (error) { report(error); }
  }
  function download() {
    rangeStart = null;
    return downloadItems(visible.filter(e=>selected.has(e.path)), 'chooseDownloadFolder');
  }
  dl.onclick = download;
  function bind(row, open, entry, activate) {
    row.dataset.path = entry.path;
    row.classList.toggle('file-selected',selected.has(entry.path));
    open.setAttribute('aria-pressed',String(selected.has(entry.path)));
    row.addEventListener('click',e=>{
      if (e.target.closest('.file-rename') || !active()) return;
      if (suppressClick && e.detail !== 0) { suppressClick=false; return; }
      if (e.ctrlKey || e.shiftKey || rangeStart !== null || (selected.size && !entry.directory)) select(entry,e);
      else { clear(); activate(); }
    });
    row.onpointerdown = e=>{
      if (e.button!==0 || !e.isPrimary ||
          e.target.closest('.file-rename') || !active() || dragSession) return;
      cancelPress(); suppressClick=false;
      if (e.ctrlKey || e.shiftKey) return;
      const press = gesture = {row,x:e.clientX,y:e.clientY,pointer:e.pointerId};
      row.classList.add('drag-ready');
      press.timer = setTimeout(()=>{
        press.armed=true; suppressClick=true;
        row.classList.add('drag-armed');
        row.setPointerCapture(press.pointer);
      },320);
    };
    row.onpointermove = async e=>{
      if (dragSession || gesture?.row!==row || gesture.pointer!==e.pointerId ||
          Math.hypot(e.clientX-gesture.x,e.clientY-gesture.y)<=6) return;
      const start=gesture.armed && (e.buttons & 1) && active();
      suppressClick=true;
      if (!start) { cancelPress(); return; }
      const items=selected.has(entry.path)?visible.filter(x=>selected.has(x.path)):[entry];
      rangeStart=null;dragSession=current().id;row.classList.add('drag-out');
      try {
        await downloadItems(items, 'dragDownload');
      } finally { cancelPress();row.classList.remove('drag-out');dragSession=null; }
    };
    row.onpointerleave = ()=>{if (gesture?.row===row && !gesture.armed) cancelPress();};
    row.ondragstart = e=>e.preventDefault();
  }
  window.addEventListener('pointerup',cancelPress,true);
  window.addEventListener('pointercancel',cancelPress,true);
  window.addEventListener('blur',cancelPress);
  panel.addEventListener('keydown',e=>{
    if(e.key==='Escape' && dragSession){e.preventDefault();call('cancelFileDrag',{id:dragSession}).catch(report);return;}
    if(e.key==='Escape' && (selected.size || gesture)){cancelPress();clear();e.preventDefault();}
  });
  const external = e=>e.dataTransfer.types.includes('Files');
  panel.addEventListener('dragover',e=>{
    if (!external(e)) return;
    e.preventDefault();
    const allowed=active() && !dragSession;
    e.dataTransfer.dropEffect=allowed?'copy':'none';
    panel.classList.toggle('drop-upload',allowed);
  });
  panel.addEventListener('dragleave',e=>{if(!panel.contains(e.relatedTarget))panel.classList.remove('drop-upload');});
  panel.addEventListener('drop',e=>{
    panel.classList.remove('drop-upload');
    if(!external(e)) return;
    e.preventDefault();
    if(active() && !dragSession && e.dataTransfer.files.length) upload(Array.from(e.dataTransfer.files));
  });
  return {list,bind,context,download,count:()=>selected.size};
}
