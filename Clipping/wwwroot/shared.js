'use strict';
const $ = id => document.getElementById(id);
const renderCache = new Map();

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

function renderedView(job) {
  const container = element('section', null, 'rendered-clips');
  container.append(element('h3', `${job.renderedClipCount} ${job.renderSettings?.captions?.enabled ? 'captioned vertical MP4s' : 'vertical MP4s - captions disabled'}`));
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
        zip.setAttribute('aria-disabled', 'true'); exportError.textContent = ''; exportHint.textContent = 'Checking files before ZIP download...';
        try {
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
        const score = job.isManual ? '' : `AI score ${clip.engagementScore}/10 - `;
        card.append(element('h4', clip.title), video,
          element('p', `${clip.durationSeconds.toFixed(2)} seconds - ${score}${(clip.bytes / 1024 / 1024).toFixed(1)} MiB`, 'muted'), download);
        grid.append(card);
      }
      container.append(grid);
    } catch (error) { container.append(element('p', error.message, 'error')); }
  }
  load();
  return container;
}