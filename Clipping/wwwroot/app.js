'use strict';
const $ = id => document.getElementById(id);
let maxUploadBytes = 0;
let submitting = false;
let configured = false;
const transcriptCache = new Map();
const expandedTranscripts = new Set();
const jobCards = new Map();
const candidateCache = new Map();
const renderCache = new Map();
const cropSettings = new Map();
const suggestionStates = ['ReadyForVideoGeneration', 'QueuedForRendering', 'RenderingVideos', 'ReadyForCaptions', 'ReadyForExport'];
const transcriptStates = ['ReadyForClipSelection', 'QueuedForClipSelection', 'SelectingClips', ...suggestionStates];

function selectionInput() {
  return {
    ollamaModel: $('ollama-model').value.trim(),
    numberOfClips: Number($('clip-count').value),
    minClipDurationSeconds: Number($('clip-min').value),
    maxClipDurationSeconds: Number($('clip-max').value),
    preferredClipDurationSeconds: Number($('clip-preferred').value)
  };
}

function postJson(url, input) {
  return api(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(input) });
}

async function api(url, options) {
  const response = await fetch(url, options);
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new Error(body?.detail || body?.message || `Request failed (${response.status}).`);
  }
  return response.json();
}

function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text) node.textContent = text;
  if (className) node.className = className;
  return node;
}

async function checkSystem() {
  $('refresh-system').disabled = true;
  try {
    const status = await api('/api/system/status');
    maxUploadBytes = status.maxUploadBytes;
    $('system-summary').textContent = status.transcriptionReady
      ? `Local transcription is ready. ${status.youTubeReady ? 'YouTube tools are installed.' : 'YouTube tools need setup.'} ${status.clipSelectionReady ? 'Local clip analysis model is installed.' : 'Ollama/model needs setup; transcripts can still be generated and restored.'}`
      : 'Transcription tools need setup. Saved transcripts can still be restored and analyzed when Ollama is available.';
    $('system-summary').textContent += status.renderingReady
      ? ' FFmpeg rendering is ready; saved suggestions can be rendered without Ollama.'
      : ' FFmpeg/ffprobe need setup before rendering.';
    $('dependencies').replaceChildren(...status.dependencies.map(dep => {
      const li = element('li');
      li.append(element('strong', `${dep.available ? '✓' : '!'} ${dep.name}`, dep.available ? 'available' : 'missing'), element('div', dep.message));
      if (!dep.available) li.append(element('div', dep.setup, 'muted'));
      return li;
    }));
    if (!configured) {
      $('ollama-model').value = status.ollamaModel;
      $('whisper-model').replaceChildren(...status.whisperModels.map(name => {
        const option = element('option', name); option.value = name; return option;
      }));
      $('whisper-model').value = status.defaultWhisperModel;
      $('clip-count').value = status.clipSelection.numberOfClips;
      $('clip-min').value = status.clipSelection.minClipDurationSeconds;
      $('clip-max').value = status.clipSelection.maxClipDurationSeconds;
      $('clip-preferred').value = status.clipSelection.preferredClipDurationSeconds;
      configured = true;
    }
    $('ollama-models').replaceChildren(...status.ollamaModels.map(name => {
      const option = element('option'); option.value = name; return option;
    }));
    $('file-info').textContent = `MP4, MOV, MKV, WebM, AVI · up to ${Math.floor(maxUploadBytes / 1024 / 1024)} MiB`;
  } catch (error) {
    $('system-summary').textContent = error.message;
  } finally {
    $('refresh-system').disabled = false;
    $('submit-job').disabled = submitting || !configured;
  }
}

function showFile() {
  const file = $('video-file').files[0];
  $('file-info').textContent = file ? `${file.name} · ${(file.size / 1024 / 1024).toFixed(1)} MiB` : 'MP4, MOV, MKV, WebM, AVI';
}
$('video-file').addEventListener('change', showFile);
for (const event of ['dragenter', 'dragover']) $('drop-zone').addEventListener(event, e => { e.preventDefault(); $('drop-zone').classList.add('drag'); });
for (const event of ['dragleave', 'drop']) $('drop-zone').addEventListener(event, e => { e.preventDefault(); $('drop-zone').classList.remove('drag'); });
$('drop-zone').addEventListener('drop', e => {
  if (e.dataTransfer.files.length !== 1) { $('form-error').textContent = 'Drop exactly one video.'; return; }
  $('video-file').files = e.dataTransfer.files;
  showFile();
});
$('refresh-system').addEventListener('click', checkSystem);

$('job-form').addEventListener('submit', async e => {
  e.preventDefault();
  $('form-error').textContent = '';
  const file = $('video-file').files[0];
  const url = $('youtube-url').value.trim();
  if (Boolean(file) === Boolean(url)) { $('form-error').textContent = 'Choose exactly one video file or YouTube URL.'; return; }
  if (file && (file.size === 0 || file.size > maxUploadBytes)) { $('form-error').textContent = 'The video is empty or exceeds the upload limit.'; return; }
  const data = new FormData();
  if (file) data.append('video', file); else data.append('youtubeUrl', url);
  data.append('authorized', String($('authorized').checked));
  data.append('ollamaModel', $('ollama-model').value);
  data.append('whisperModel', $('whisper-model').value);
  const selection = selectionInput();
  for (const key of ['numberOfClips', 'minClipDurationSeconds', 'maxClipDurationSeconds', 'preferredClipDurationSeconds']) data.append(key, String(selection[key]));
  submitting = true;
  $('submit-job').disabled = true;
  $('submit-job').textContent = 'Receiving input…';
  try {
    await api('/api/jobs', { method: 'POST', body: data });
    $('youtube-url').value = '';
    $('video-file').value = '';
    showFile();
    await refreshJobs();
  } catch (error) { $('form-error').textContent = error.message; }
  finally { submitting = false; $('submit-job').disabled = !configured; $('submit-job').textContent = 'Analyze video'; }
});

async function refreshSaved() {
  $('refresh-saved').disabled = true;
  try {
    const saved = await api('/api/saved-transcripts');
    $('saved-error').textContent = '';
    const available = saved.filter(item => !jobCards.has(item.id));
    $('saved-transcripts').replaceChildren(...(available.length ? available.map(item => {
      const row = element('div', null, 'job');
      row.append(element('code', item.id), element('p', `Saved ${new Date(item.savedAt).toLocaleString()} · ${Math.ceil(item.transcriptBytes / 1024)} KiB`, 'muted'));
      const button = element('button', 'Restore transcript', 'secondary'); button.type = 'button';
      button.disabled = !configured;
      button.addEventListener('click', async () => {
        button.disabled = true;
        try {
          await postJson(`/api/saved-transcripts/${item.id}/restore`, selectionInput());
          await refreshJobs();
          await refreshSaved();
        } catch (error) { $('saved-error').textContent = error.message; button.disabled = false; }
      });
      row.append(button);
      const restoreClips = element('button', 'Restore saved suggestions', 'secondary'); restoreClips.type = 'button';
      restoreClips.disabled = !configured;
      restoreClips.addEventListener('click', async () => {
        button.disabled = true; restoreClips.disabled = true;
        try {
          await postJson(`/api/saved-transcripts/${item.id}/restore`, { ...selectionInput(), restoreCandidates: true });
          await refreshJobs();
          await refreshSaved();
        } catch (error) { $('saved-error').textContent = error.message; button.disabled = false; restoreClips.disabled = false; }
      });
      row.append(restoreClips);
      const restoreVideos = element('button', 'Restore saved videos', 'secondary'); restoreVideos.type = 'button';
      restoreVideos.disabled = !configured;
      restoreVideos.addEventListener('click', async () => {
        restoreVideos.disabled = true;
        try {
          await postJson(`/api/saved-transcripts/${item.id}/restore`, { ...selectionInput(), restoreVideos: true });
          await refreshJobs(); await refreshSaved();
        } catch (error) { $('saved-error').textContent = error.message; restoreVideos.disabled = false; }
      });
      row.append(restoreVideos);
      return row;
    }) : [element('p', 'No additional saved transcripts found. Saved videos already tracked appear below.', 'muted')]));
  } catch (error) { $('saved-error').textContent = error.message; }
  finally { $('refresh-saved').disabled = false; }
}
$('refresh-saved').addEventListener('click', refreshSaved);

function candidateView(job) {
  const container = element('section', null, 'candidates');
  container.append(element('h3', `${job.candidateCount} source clip suggestions`));
  async function load() {
    try {
      const cached = candidateCache.get(job.id);
      let result = cached?.updatedAt === job.updatedAt ? cached.result : null;
      if (!result) {
        result = await api(`/api/jobs/${job.id}/candidates`);
        candidateCache.set(job.id, { updatedAt: job.updatedAt, result });
      }
      for (const warning of result.warnings) container.append(element('p', warning, 'muted'));
      const grid = element('div', null, 'candidate-grid');
      for (const clip of result.candidates) {
        const card = element('article', null, 'candidate');
        card.append(element('h4', clip.title), element('p', `${clip.startSeconds.toFixed(2)}–${clip.endSeconds.toFixed(2)}s · ${clip.durationSeconds.toFixed(1)} seconds · AI score ${clip.engagementScore}/10`, 'muted'),
          element('p', clip.description), element('p', `Opening: ${clip.openingHook}`), element('p', `Why: ${clip.reason}`), element('blockquote', clip.sourceQuote));
        grid.append(card);
      }
      const download = element('a', 'Download candidate JSON');
      download.href = `/api/jobs/${job.id}/candidates`; download.download = `candidates-${job.id}.json`;
      container.append(download, grid);
    } catch (error) { container.append(element('p', error.message, 'error')); }
  }
  load();
  return container;
}

function transcriptView(job) {
  const details = element('details');
  details.open = expandedTranscripts.has(job.id);
  const summary = element('summary', `View transcript (${job.segmentCount} segments)`);
  const content = element('div', null, 'transcript');
  let loading = false;
  let rendered = false;
  details.append(summary, content);
  function render(transcript) {
    if (rendered) return;
    rendered = true;
    content.replaceChildren(element('p', `${transcript.language} · ${transcript.durationSeconds.toFixed(1)} seconds · ${transcript.timing}`, 'muted'));
    content.append(...transcript.warnings.map(warning => element('p', warning, 'error')));
    // Limit browser DOM size for long recordings; the JSON download contains every segment.
    const lines = transcript.segments.slice(0, 500).map(segment =>
      element('p', `[${segment.startSeconds.toFixed(2)}–${segment.endSeconds.toFixed(2)}s] ${segment.text}`));
    content.append(...lines);
    if (transcript.segments.length > 500) content.append(element('p', 'Showing the first 500 segments. Download JSON for the full transcript.', 'muted'));
    const link = element('a', 'Download transcript JSON');
    link.href = `/api/jobs/${job.id}/transcript`;
    link.download = `transcript-${job.id}.json`;
    details.insertBefore(link, content);
  }
  async function load() {
    if (loading || rendered) return;
    if (transcriptCache.has(job.id)) {
      render(transcriptCache.get(job.id));
      return;
    }
    loading = true;
    content.textContent = 'Loading transcript…';
    try {
      const transcript = await api(`/api/jobs/${job.id}/transcript`);
      transcriptCache.set(job.id, transcript);
      render(transcript);
    } catch (error) { content.replaceChildren(element('p', error.message, 'error')); }
    finally { loading = false; }
  }
  details.addEventListener('toggle', () => {
    if (details.open) { expandedTranscripts.add(job.id); load(); }
    else expandedTranscripts.delete(job.id);
  });
  if (details.open) load();
  return details;
}

function renderControls(job) {
  const form = element('form', null, 'render-controls');
  form.append(element('h3', 'Vertical MP4 rendering'));
  const initial = cropSettings.get(job.id) || job.renderSettings || { strategy: 'Center', horizontalPosition: 0.5, verticalPosition: 0.5 };
  const strategy = element('select'); strategy.id = `crop-${job.id}`;
  for (const [value, text] of [['Center', 'Center crop'], ['Manual', 'Manual crop'], ['Fit', 'Fit full video - black bars']]) {
    const option = element('option', text); option.value = value; strategy.append(option);
  }
  strategy.value = initial.strategy;
  const label = element('label', 'Video framing'); label.htmlFor = strategy.id;
  form.append(label, strategy);
  const horizontal = element('input'); const vertical = element('input');
  for (const [input, name, value, text] of [
    [horizontal, 'horizontal', initial.horizontalPosition, 'Horizontal: 0% left — 100% right'],
    [vertical, 'vertical', initial.verticalPosition, 'Vertical: 0% top — 100% bottom']
  ]) {
    input.type = 'range'; input.min = '0'; input.max = '100'; input.step = '1'; input.value = String(value * 100);
    input.id = `${name}-${job.id}`;
    const positionLabel = element('label', text); positionLabel.htmlFor = input.id;
    form.append(positionLabel, input);
  }
  const captionEnabled = element('input'); captionEnabled.type = 'checkbox'; captionEnabled.id = `caption-enabled-${job.id}`;
  const captions = initial.captions || { enabled: false, fontFamily: 'Arial', fontSize: 64, textColor: '#FFFFFF', highlightColor: '#FFFF00', position: 'Bottom' };
  captionEnabled.checked = captions.enabled;
  const captionFont = element('select'); captionFont.id = `caption-font-${job.id}`;
  for (const family of ['Arial', 'Segoe UI', 'Verdana']) { const option = element('option', family); option.value = family; captionFont.append(option); }
  captionFont.value = captions.fontFamily;
  const captionSize = element('input'); captionSize.type = 'number'; captionSize.min = '32'; captionSize.max = '80'; captionSize.step = '1'; captionSize.value = String(captions.fontSize);
  captionSize.id = `caption-size-${job.id}`; captionSize.required = true;
  const captionText = element('input'); captionText.type = 'color'; captionText.id = `caption-text-${job.id}`; captionText.value = captions.textColor;
  const captionHighlight = element('input'); captionHighlight.type = 'color'; captionHighlight.id = `caption-highlight-${job.id}`; captionHighlight.value = captions.highlightColor;
  const captionPosition = element('select'); captionPosition.id = `caption-position-${job.id}`;
  for (const position of ['Top', 'Center', 'Bottom']) { const option = element('option', position); option.value = position; captionPosition.append(option); }
  captionPosition.value = captions.position;
  for (const [input, text] of [[captionEnabled, 'Enable word-highlighted captions'], [captionFont, 'Font family'],
    [captionSize, 'Font size (pixels)'], [captionText, 'Text color'], [captionHighlight, 'Highlight color'], [captionPosition, 'Caption position']]) {
    const captionLabel = element('label', text); captionLabel.htmlFor = input.id;
    form.append(captionLabel, input);
  }
  const position = element('p', null, 'muted');
  function current() {
    return {
      strategy: strategy.value,
      horizontalPosition: Number(horizontal.value) / 100,
      verticalPosition: Number(vertical.value) / 100,
      captions: {
        enabled: captionEnabled.checked,
        fontFamily: captionFont.value,
        fontSize: Number(captionSize.value),
        textColor: captionText.value,
        highlightColor: captionHighlight.value,
        position: captionPosition.value
      }
    };
  }
  function update() {
    horizontal.disabled = vertical.disabled = strategy.value !== 'Manual';
    position.textContent = strategy.value === 'Fit'
      ? 'Keeps the full picture centered in a 9:16 frame without cropping. Landscape video has black bars above and below; taller video may have bars on the sides.'
      : `Position: ${horizontal.value}% horizontal, ${vertical.value}% vertical. The axis without excess image area is unaffected.`;
    cropSettings.set(job.id, current());
    const enabled = captionEnabled.checked;
    captionFont.disabled = !enabled;
    captionSize.disabled = !enabled;
    captionText.disabled = !enabled;
    captionHighlight.disabled = !enabled;
    captionPosition.disabled = !enabled;
  }
  for (const input of [strategy, horizontal, vertical, captionEnabled, captionFont, captionSize, captionText, captionHighlight, captionPosition]) input.addEventListener('input', update);
  update();
  const button = element('button', 'Render MP4s with these settings'); button.type = 'submit';
  const error = element('p', null, 'error'); error.setAttribute('role', 'alert');
  form.append(position, element('p', 'Optional captions use saved word timestamps, bold outlined text and a moving active-word highlight. Review timing before publishing.', 'muted'), button, error);
  form.addEventListener('submit', async e => {
    e.preventDefault(); button.disabled = true; error.textContent = '';
    try { await postJson(`/api/jobs/${job.id}/render`, current()); renderCache.delete(job.id); await refreshJobs(); }
    catch (failure) { error.textContent = failure.message; button.disabled = false; }
  });
  return form;
}

function renderedView(job) {
  const container = element('section', null, 'rendered-clips');
  container.append(element('h3', `${job.renderedClipCount} ${job.renderSettings?.captions?.enabled ? 'captioned vertical MP4s' : 'vertical MP4s — captions disabled'}`));
  async function load() {
    try {
      const cached = renderCache.get(job.id);
      const result = cached?.updatedAt === job.updatedAt ? cached.result : await api(`/api/jobs/${job.id}/clips`);
      renderCache.set(job.id, { updatedAt: job.updatedAt, result });
      for (const warning of result.warnings || []) container.append(element('p', warning, 'muted'));
      const zip = element('a', 'Download all MP4s as ZIP', 'download-all');
      zip.href = `/api/jobs/${job.id}/download-all?generation=${result.generationId}`;
      zip.download = `shorts-${job.id}.zip`;
      const exportError = element('p', null, 'error'); exportError.setAttribute('role', 'alert');
      const exportHint = element('p', 'ZIP contains the current MP4s only. Keep the app running until the download finishes.', 'muted');
      zip.addEventListener('click', async event => {
        event.preventDefault();
        if (zip.getAttribute('aria-disabled') === 'true') return;
        zip.setAttribute('aria-disabled', 'true'); exportError.textContent = ''; exportHint.textContent = 'Checking files before ZIP download…';
        try {
          // Validate before native browser download, avoiding buffering large ZIPs in JavaScript.
          const response = await fetch(`${zip.href}&validateOnly=true`);
          if (!response.ok) { const body = await response.json(); throw new Error(body.detail || 'ZIP preparation failed.'); }
          await response.json();
          const native = element('a'); native.href = zip.href; native.download = zip.download;
          document.body.append(native); native.click(); native.remove();
          exportHint.textContent = 'ZIP download started. Keep the app running until it finishes.';
        } catch (error) { exportError.textContent = error.message; exportHint.textContent = 'Fix the error and retry ZIP export.'; }
        finally { zip.removeAttribute('aria-disabled'); }
      });
      container.append(zip, exportHint, exportError);
      const grid = element('div', null, 'candidate-grid');
      for (const clip of result.clips) {
        const card = element('article', null, 'candidate');
        const url = `/api/jobs/${job.id}/clips/${clip.id}/download?generation=${result.generationId}`;
        const video = element('video'); video.controls = true; video.preload = 'metadata'; video.playsInline = true;
        video.src = `${url}&preview=true`; video.setAttribute('aria-label', clip.title);
        video.addEventListener('play', () => {
          for (const other of document.querySelectorAll('.rendered-clips video')) if (other !== video) other.pause();
        });
        video.addEventListener('error', () => { card.append(element('p', 'Video could not be loaded. Check that the file still exists or render again.', 'error')); }, { once: true });
        const download = element('a', 'Download MP4'); download.href = url; download.download = `short-${clip.id}.mp4`;
        card.append(element('h4', clip.title), video,
          element('p', `${clip.durationSeconds.toFixed(2)} seconds · AI score ${clip.engagementScore}/10 · ${(clip.bytes / 1024 / 1024).toFixed(1)} MiB`, 'muted'), download);
        grid.append(card);
      }
      container.append(grid);
    } catch (error) { container.append(element('p', error.message, 'error')); }
  }
  load();
  return container;
}

async function refreshJobs() {
  try {
    const jobs = await api('/api/jobs');
    for (const id of jobCards.keys()) {
      if (!jobs.some(job => job.id === id)) {
        jobCards.get(id).card.remove();
        jobCards.delete(id);
      }
    }
    for (const id of transcriptCache.keys()) {
      if (!jobs.some(job => job.id === id && transcriptStates.includes(job.status))) {
        transcriptCache.delete(id);
        expandedTranscripts.delete(id);
      }
    }
    for (const id of candidateCache.keys()) {
      if (!jobs.some(job => job.id === id && suggestionStates.includes(job.status))) candidateCache.delete(id);
    }
    for (const id of renderCache.keys()) {
      if (!jobs.some(job => job.id === id && ['ReadyForCaptions', 'ReadyForExport'].includes(job.status))) renderCache.delete(id);
    }
    for (const id of cropSettings.keys()) { if (!jobs.some(job => job.id === id)) cropSettings.delete(id); }
    $('jobs-error').textContent = '';
    if (!jobs.length) {
      if (!$('jobs').querySelector('.muted')) $('jobs').replaceChildren(element('p', 'No jobs yet.', 'muted'));
      return;
    }
    if (!jobCards.size) $('jobs').replaceChildren();
    jobs.forEach((job, index) => {
      const signature = JSON.stringify(job);
      const existing = jobCards.get(job.id);
      if (existing?.signature === signature) return;
      const card = element('article', null, 'job');
      card.append(element('h3', `${job.sourceName} — ${job.status}`), element('code', job.id), element('p', job.step));
      const progress = element('progress'); progress.max = 100; progress.value = job.progress;
      progress.setAttribute('aria-label', `Job progress: ${job.progress}%`);
      card.append(progress, element('p', `${job.progress}% · Whisper: ${job.whisperModel} · Ollama: ${job.ollamaModel}`, 'muted'));
      if (job.error) card.append(element('p', job.error, 'error'));
      if (job.segmentCount > 0 && transcriptStates.includes(job.status)) card.append(transcriptView(job));
      if (['ReadyForCaptions', 'ReadyForExport'].includes(job.status)) card.append(renderedView(job));
      if (['ReadyForVideoGeneration', 'ReadyForCaptions', 'ReadyForExport'].includes(job.status)) {
        const review = element('details');
        review.open = job.status === 'ReadyForVideoGeneration';
        review.append(element('summary', 'Review suggestions and change crop/caption settings'), candidateView(job), renderControls(job));
        card.append(review);
      }
      if (['ReadyForClipSelection', 'ReadyForVideoGeneration', 'ReadyForCaptions', 'ReadyForExport'].includes(job.status)) {
        const analyze = element('button', job.status === 'ReadyForClipSelection' ? 'Analyze transcript with settings above' : 'Reanalyze with settings above');
        analyze.type = 'button';
        analyze.addEventListener('click', async () => {
          analyze.disabled = true;
          try {
            await postJson(`/api/jobs/${job.id}/select-clips`, selectionInput());
            candidateCache.delete(job.id);
            await refreshJobs();
          } catch (error) { $('jobs-error').textContent = error.message; analyze.disabled = false; }
        });
        card.append(analyze);
      }
      if (!['Failed', 'Cancelled'].includes(job.status)) {
        const cancel = element('button', 'Cancel / discard', 'secondary');
        cancel.type = 'button';
        cancel.addEventListener('click', async () => {
          cancel.disabled = true;
          try { await api(`/api/jobs/${job.id}/cancel`, { method: 'POST' }); await refreshJobs(); }
          catch (error) { $('jobs-error').textContent = error.message; cancel.disabled = false; }
        });
        card.append(cancel);
      }
      if (existing) existing.card.replaceWith(card);
      else $('jobs').insertBefore(card, $('jobs').children[index] || null);
      jobCards.set(job.id, { signature, card });
    });
  } catch (error) { $('jobs-error').textContent = error.message; }
}

checkSystem().then(refreshSaved);
(async function poll() {
  await refreshJobs();
  setTimeout(poll, 2000);
})();