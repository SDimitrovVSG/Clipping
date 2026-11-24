'use strict';
const cards = new Map();
const drafts = new Map();
let maxBytes = 0;
let uploading = false;

async function checkTools() {
  $('refresh-system').disabled = true;
  try {
    const status = await api('/api/manual-system/status');
    maxBytes = status.maxUploadBytes;
    $('system-summary').textContent = `${status.renderingReady ? 'Video tools ready.' : 'FFmpeg/ffprobe need setup.'} ${status.youTubeReady ? 'YouTube tools installed.' : 'YouTube tools need setup; local uploads are available when FFmpeg is installed.'} Maximum ${(maxBytes / 1024 / 1024).toFixed(0)} MiB, ${(status.maxVideoDurationSeconds / 3600).toFixed(1)} hours. Ollama and Whisper are not needed.`;
  } catch (error) { $('system-summary').textContent = error.message; }
  finally { $('refresh-system').disabled = false; }
}
$('refresh-system').addEventListener('click', checkTools);
$('video-file').addEventListener('change', () => {
  const file = $('video-file').files[0];
  $('file-info').textContent = file ? `${file.name} - ${(file.size / 1024 / 1024).toFixed(1)} MiB` : 'MP4, MOV, MKV, WebM, AVI';
});
for (const name of ['dragenter', 'dragover']) $('drop-zone').addEventListener(name, event => { event.preventDefault(); $('drop-zone').classList.add('drag'); });
for (const name of ['dragleave', 'drop']) $('drop-zone').addEventListener(name, event => { event.preventDefault(); $('drop-zone').classList.remove('drag'); });
$('drop-zone').addEventListener('drop', event => {
  if (event.dataTransfer.files.length !== 1) { $('form-error').textContent = 'Drop exactly one video file.'; return; }
  $('video-file').files = event.dataTransfer.files;
  $('video-file').dispatchEvent(new Event('change'));
});
$('manual-source').addEventListener('submit', async event => {
  event.preventDefault();
  if (uploading) return;
  $('form-error').textContent = '';
  const file = $('video-file').files[0];
  const url = $('youtube-url').value.trim();
  if (Boolean(file) === Boolean(url)) { $('form-error').textContent = 'Choose exactly one video file or YouTube URL.'; return; }
  if (file && maxBytes && file.size > maxBytes) { $('form-error').textContent = 'The video exceeds the configured file-size limit.'; return; }
  uploading = true; $('prepare').disabled = true; $('prepare').textContent = 'Receiving video...';
  try {
    const form = new FormData();
    form.set('authorized', String($('authorized').checked));
    if (file) form.set('video', file); else form.set('youtubeUrl', url);
    await api('/api/manual-jobs', { method: 'POST', body: form });
    $('manual-source').reset(); $('video-file').dispatchEvent(new Event('change'));
    await refreshJobs();
  } catch (error) { $('form-error').textContent = error.message; }
  finally { uploading = false; $('prepare').disabled = false; $('prepare').textContent = 'Prepare video'; }
});

function parseTime(text) {
  const parts = text.trim().split(':').map(part => part.trim());
  if (parts.length < 1 || parts.length > 3 || parts.some((part, index) => !new RegExp(index === parts.length - 1 ? '^\\d+(?:\\.\\d+)?$' : '^\\d+$').test(part)))
    throw new Error('Use seconds, M:SS or H:MM:SS (dot for decimals).');
  if (parts.some((part, index) => index > 0 && Number(part) >= 60)) throw new Error('Minutes/seconds after a colon must be below 60.');
  const value = parts.reduce((total, part) => total * 60 + Number(part), 0);
  if (!Number.isFinite(value)) throw new Error('Timestamp is too large.');
  return value;
}

function controls(job) {
  const host = element('div');
  async function load() {
    try {
      if (!drafts.has(job.id)) {
        const plan = await api(`/api/manual-jobs/${job.id}/ranges`);
        drafts.set(job.id, { clips: plan.clips.length ? plan.clips.map(c => ({ start: String(c.startSeconds), end: String(c.endSeconds) })) : [{ start: '', end: '' }], strategy: job.renderSettings?.strategy || 'Fit' });
      }
      const draft = drafts.get(job.id);
      const form = element('form', null, 'render-controls');
      form.append(element('h3', `Video duration: ${job.durationSeconds.toFixed(3)} seconds`));
      const count = element('input'); count.type = 'number'; count.min = '1'; count.max = '10'; count.step = '1'; count.required = true; count.value = String(draft.clips.length); count.id = `count-${job.id}`;
      const countLabel = element('label', 'Number of clips'); countLabel.htmlFor = count.id;
      const rows = element('div', null, 'manual-ranges');
      function drawRows() {
        rows.replaceChildren();
        draft.clips.forEach((clip, index) => {
          const row = element('fieldset', null, 'manual-range'); row.append(element('legend', `Clip ${index + 1}`));
          const columns = element('div', null, 'columns');
          for (const [key, title] of [['start', 'Start'], ['end', 'End']]) {
            const column = element('div'); const input = element('input'); input.type = 'text'; input.required = true; input.maxLength = 32;
            input.placeholder = key === 'start' ? '0:45' : '1:25'; input.value = clip[key]; input.id = `${job.id}-${index}-${key}`;
            const label = element('label', title); label.htmlFor = input.id;
            input.addEventListener('input', () => { clip[key] = input.value; });
            column.append(label, input); columns.append(column);
          }
          row.append(columns); rows.append(row);
        });
      }
      count.addEventListener('change', () => {
        if (!count.checkValidity()) return;
        const size = Number(count.value);
        while (draft.clips.length < size) draft.clips.push({ start: '', end: '' });
        draft.clips.length = size; drawRows();
      });
      drawRows();
      const framing = element('select'); framing.id = `framing-${job.id}`;
      for (const [value, text] of [['Center', 'Fill 9:16 - center crop (cuts sides)'], ['Fit', 'Fit full video - black bars']]) {
        const option = element('option', text); option.value = value; framing.append(option);
      }
      framing.value = draft.strategy;
      framing.addEventListener('change', () => { draft.strategy = framing.value; });
      const framingLabel = element('label', 'Video framing for this batch'); framingLabel.htmlFor = framing.id;
      const button = element('button', 'Render these clips'); button.type = 'submit';
      const error = element('p', null, 'error'); error.setAttribute('role', 'alert');
      form.append(countLabel, count, rows, framingLabel, framing,
        element('p', 'Fit preserves the whole picture centered in 1080x1920, with black bars above/below landscape video. Fill crops to cover the frame. Original audio is kept; no AI captions are added.', 'muted'), button, error);
      form.addEventListener('submit', async event => {
        event.preventDefault(); error.textContent = ''; button.disabled = true;
        try {
          if (Number(count.value) !== draft.clips.length) throw new Error('Finish choosing the number of clips first.');
          draft.clips.forEach((clip, index) => {
            const start = parseTime(clip.start), end = parseTime(clip.end);
            if (start < 0 || end > job.durationSeconds || end - start < 1 || end - start > 180)
              throw new Error(`Clip ${index + 1}: choose a 1-180 second range inside this video, with start before end.`);
          });
          await postJson(`/api/manual-jobs/${job.id}/render`, { clips: draft.clips, settings: { strategy: framing.value, horizontalPosition: 0.5, verticalPosition: 0.5 } });
          renderCache.delete(job.id); await refreshJobs();
        } catch (failure) { error.textContent = failure.message; button.disabled = false; }
      });
      host.replaceChildren(form);
    } catch (error) {
      const retry = element('button', 'Reload clip controls'); retry.type = 'button'; retry.addEventListener('click', load);
      host.replaceChildren(element('p', error.message, 'error'), retry);
    }
  }
  load(); return host;
}

async function refreshJobs() {
  try {
    const jobs = (await api('/api/jobs')).filter(job => job.isManual);
    for (const [id, entry] of cards) if (!jobs.some(job => job.id === id)) { entry.card.remove(); cards.delete(id); drafts.delete(id); renderCache.delete(id); }
    $('jobs-error').textContent = '';
    if (!jobs.length) { $('jobs').replaceChildren(element('p', 'No manual jobs yet. Add a video above or restore one below.', 'muted')); return; }
    if (!cards.size) $('jobs').replaceChildren();
    for (const job of jobs) {
      const signature = JSON.stringify(job), existing = cards.get(job.id);
      if (existing?.signature === signature) continue;
      const card = element('article', null, 'job');
      card.append(element('h3', `${job.sourceName} - ${job.status}`), element('code', job.id), element('p', job.step));
      const progress = element('progress'); progress.max = 100; progress.value = job.progress; progress.setAttribute('aria-label', `Progress ${job.progress}%`); card.append(progress);
      if (job.error) card.append(element('p', job.error, 'error'));
      const rendered = ['ReadyForCaptions', 'ReadyForExport'].includes(job.status);
      if (rendered) card.append(renderedView(job));
      if (rendered || job.status === 'ReadyForVideoGeneration') {
        const details = element('details'); details.open = !rendered;
        details.append(element('summary', 'Set clip times and video framing'), controls(job)); card.append(details);
      }
      if (!['Failed', 'Cancelled'].includes(job.status)) {
        const cancel = element('button', 'Cancel / discard', 'secondary'); cancel.type = 'button';
        cancel.addEventListener('click', async () => {
          cancel.disabled = true;
          try { await api(`/api/jobs/${job.id}/cancel`, { method: 'POST' }); await refreshJobs(); }
          catch (error) { $('jobs-error').textContent = error.message; cancel.disabled = false; }
        }); card.append(cancel);
      }
      if (existing) existing.card.replaceWith(card); else $('jobs').append(card);
      cards.set(job.id, { signature, card });
    }
  } catch (error) { $('jobs-error').textContent = error.message; }
}

async function refreshSaved() {
  $('refresh-saved').disabled = true; $('saved-error').textContent = '';
  try {
    const saved = await api('/api/saved-manual');
    $('saved-manual').replaceChildren();
    if (!saved.length) $('saved-manual').append(element('p', 'No saved manual videos yet.', 'muted'));
    for (const item of saved) {
      const row = element('article', null, 'job'); row.append(element('code', item.id));
      for (const [restoreVideos, text] of [[false, 'Restore source and ranges'], [true, 'Restore saved MP4s']]) {
        const button = element('button', text, 'secondary'); button.type = 'button';
        button.addEventListener('click', async () => {
          button.disabled = true;
          try { await postJson(`/api/saved-manual/${item.id}/restore`, { restoreVideos }); await refreshJobs(); }
          catch (error) { $('saved-error').textContent = error.message; }
          finally { button.disabled = false; }
        }); row.append(button);
      } $('saved-manual').append(row);
    }
  } catch (error) { $('saved-error').textContent = error.message; }
  finally { $('refresh-saved').disabled = false; }
}
$('refresh-saved').addEventListener('click', refreshSaved);
checkTools(); refreshSaved();
(async function poll() { await refreshJobs(); setTimeout(poll, 2000); })();