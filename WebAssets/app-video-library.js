// ── Video command-bar filter / sort state ────────────────────────────
let _videoFilter = 'all'; // 'all' | 'unwatched' | 'watched' | 'fav' | 'progress'
let _videoSort    = 'name'; // 'name' | 'folder' | 'duration' | 'year' | 'progress'
let _videoSortDir = 'asc';  // 'asc' | 'desc'
let _currentRawFiles = []; // last unfiltered file list from server
let _currentFolderRows = []; // folder/link rows shown above videos in list view

function _parseLeadingYearTitle(name) {
  const rawName = (name || '').trim();
  const m = rawName.match(/^((?:19|20)\d{2})\s*[-–—]\s*(.+)$/);
  if (!m) return { title: rawName || 'Folder', year: '' };

  const title = (m[2] || '').trim();
  return { title: title || rawName || 'Folder', year: title ? m[1] : '' };
}

function _videoVisualTitle(name) {
  return (name || '').replace(/\s*\(tt\d+\)/gi, '').trim();
}

function _toVideoFolderRow(folder, searching, idx) {
  const rawName = folder.name || folder.folder || 'Folder';
  const parsed = _parseLeadingYearTitle(rawName);
  return {
    isFolderRow: true,
    isLink: !!folder.isLink,
    virtualPath: folder.virtualPath || '',
    displayName: rawName,
    folderDisplayName: parsed.title,
    folderDisplayYear: parsed.year,
    folderDir: folder.dir || '',
    searchFolder: folder.folder || folder.name || '',
    searching: Boolean(searching),
    rowKey: 'folder:' + (folder.dir || folder.folder || folder.name || String(idx))
  };
}

function _mapVideoFoldersToListRows(folders, searching) {
  if (!Array.isArray(folders) || !folders.length) return [];
  return folders.map((f, idx) => _toVideoFolderRow(f, searching, idx));
}

function _composeVideoListRows(sortedFiles) {
  // Keep folders and folder links at the top regardless of active video sort.
  return [..._currentFolderRows, ...sortedFiles];
}

function _videoFolderCardHtml(f) {
  const folderName = f.folderDisplayName || f.displayName || 'Folder';
  const folderYear = f.folderDisplayYear || '';
  const folderTypeText = f.isLink ? 'linked folder' : 'folder';
  const folderNameJs = jsStr(folderName);
  const folderDirJs = jsStr(f.folderDir || '');
  const searchFolderJs = jsStr(f.searchFolder || folderName);
  const virtualPathJs = jsStr(f.virtualPath || '');
  const folderCtx = f.searching
    ? '_showFolderCtxMenu(event,\'' + folderDirJs + '\',\'' + searchFolderJs + '\',true)'
    : '_showFolderCtxMenu(event,\'' + folderDirJs + '\',\'' + folderNameJs + '\',false)';
  const action = f.searching
    ? 'searchLibrary(\'' + searchFolderJs + '\')'
    : 'browse(\'' + folderDirJs + '\',0,false,true,' + (f.isLink ? 'true' : 'false') + ',\'' + virtualPathJs + '\')';
  const folderInfoParts = [];
  if (folderYear) folderInfoParts.push('Year ' + folderYear);
  folderInfoParts.push(f.isLink ? 'Linked folder' : 'Folder');
  const folderInfo = folderInfoParts.join(' · ');
  const linkBadge = f.isLink ? '<span class="link-badge" title="Library link">🔗</span>' : '';

  return '<div class="movie-card video-folder-card' + (f.isLink ? ' video-folder-row-link' : '') + '" id="' + cardIdFor(f.rowKey) + '" data-path="' + esc(f.rowKey) + '" role="button" tabindex="0" aria-label="Open ' + folderTypeText + ' ' + esc(folderName) + '" onclick="' + action + '" onkeydown="activateKeyboardClick(event,this)" oncontextmenu="' + folderCtx + '">' +
    '<div class="movie-card-inner">' +
      '<div class="movie-title"><span class="vlc-folder-emoji">&#128193;</span> ' + esc(folderName) + '</div>' +
      linkBadge +
      '<div class="movie-meta">' + esc(folderInfo) + '</div>' +
    '</div>' +
    '</div>';
}

function setVideoFilter(f) {
  _videoFilter = f;
  document.querySelectorAll('#vcb-filters .vcb-pill').forEach(b => b.classList.toggle('active', b.dataset.vf === f));
  _rerenderVideoFiles();
  _videoRenderBreadcrumbTokens(Boolean(currentData?.query), currentData);
}
function setVideoSort(s) {
  if (_videoSort === s) {
    _videoSortDir = _videoSortDir === 'asc' ? 'desc' : 'asc';
  } else {
    _videoSort    = s;
    _videoSortDir = 'asc';
  }
  const sel = document.getElementById('vcb-sort');
  if (sel && sel.value !== _videoSort) sel.value = _videoSort;
  _rerenderVideoFiles();
  _videoRenderBreadcrumbTokens(Boolean(currentData?.query), currentData);
}
function _videoFilterLabel(filter) {
  return {
    all: 'All',
    unwatched: 'Unwatched',
    watched: 'Watched',
    fav: 'Favorites',
    progress: 'In Progress',
  }[filter] || filter;
}
function _videoSortLabel(sort, dir) {
  const name = {
    name: 'Name',
    folder: 'Folder',
    duration: 'Duration',
    year: 'Year',
    progress: 'Progress',
  }[sort] || sort;
  return `${name} ${dir === 'desc' ? '↓' : '↑'}`;
}
function _videoSearchResultSource(data) {
  if (!currentDir) return 'Video Root';

  const files = Array.isArray(data?.files) ? data.files : [];
  if (!files.length) return _videoSearchScopeLabel();

  let source = '';
  for (const file of files) {
    const path = _decodePath(file.path);
    const match = path?.match(/(?:^|[\\/])(@Master\.(?:Movies|Series|Anime))(?=[\\/]|$)/i);
    if (!match || (source && source.toLowerCase() !== match[1].toLowerCase())) {
      return _videoSearchScopeLabel();
    }
    source = match[1];
  }
  return source || _videoSearchScopeLabel();
}
function _videoSearchScopeLabel() {
  const directory = currentDir ? _decodePath(currentDir) : null;
  if (!directory) return '';

  const parts = directory.split(/[\\/]/).filter(Boolean);
  const masterLibrary = parts.find(part => /^@Master\.(?:Movies|Series|Anime)$/i.test(part));
  return masterLibrary || parts[parts.length - 1] || '';
}
function _videoRenderBreadcrumbTokens(searching, data, searchSource = _videoSearchResultSource(data)) {
  if (currentMode !== 'video') return;
  const bc = document.getElementById('breadcrumb');
  if (!bc || !data) return;
  bc.querySelector('#video-breadcrumb-tokens')?.remove();

  const tokens = [];
  const q = (data.query || '').trim();
  if (q && !(searching && searchSource)) tokens.push({ key: 'search', label: 'Search', value: q });
  if (_videoFilter !== 'all') tokens.push({ key: 'filter', label: 'Filter', value: _videoFilterLabel(_videoFilter) });
  if (_videoSort !== 'name' || _videoSortDir !== 'asc') {
    tokens.push({ key: 'sort', label: 'Sort', value: _videoSortLabel(_videoSort, _videoSortDir) });
  }

  if (!tokens.length) return;

  const details = tokens
    .map((token) => `${token.label}: <button class="radio-crumb-value" type="button" onclick="videoClearBreadcrumbToken('${token.key}')" title="Reset ${token.label}">${esc(token.value)}</button>`)
    .join('<span class="radio-crumb-sep">, </span>');

  const tokenContainer = document.createElement('span');
  tokenContainer.id = 'video-breadcrumb-tokens';
  tokenContainer.innerHTML = `<span> &rsaquo; </span>${details}`;
  bc.appendChild(tokenContainer);
}

function videoClearBreadcrumbToken(key) {
  if (key === 'search') {
    const search = document.getElementById('vcb-search');
    if (search) search.value = '';
    if (pendingSearchAbort) {
      pendingSearchAbort.abort();
      pendingSearchAbort = null;
    }
    browse(currentDir);
    return;
  }

  if (key === 'filter') {
    setVideoFilter('all');
    return;
  }

  if (key === 'sort') {
    _videoSort = 'name';
    _videoSortDir = 'asc';
    const sel = document.getElementById('vcb-sort');
    if (sel) sel.value = _videoSort;
    _rerenderVideoFiles();
    _videoRenderBreadcrumbTokens(Boolean(currentData?.query), currentData);
  }
}
function _applyVideoCommandBar(show) {
  const bar = document.getElementById('video-command-bar');
  const cl  = document.getElementById('count-line');
  const vtv = document.getElementById('view-toggle-video');
  // Bar lives inside the header now; show whenever we are in video mode
  if (bar) bar.style.display = show ? 'flex' : 'none';
  if (cl)  { cl.style.display = show ? '' : ''; cl.classList.toggle('vcb-active', show); }
  if (vtv) vtv.style.display = 'none';
  if (show) {
    const sel = document.getElementById('vcb-sort');
    if (sel) sel.value = _videoSort;
    document.querySelectorAll('#vcb-filters .vcb-pill').forEach(b => b.classList.toggle('active', b.dataset.vf === _videoFilter));
    _applyVcbViewBtn();
  }
}
/** Show or hide a command-bar right section (sort + count) based on whether files are present. */
function _setCbRightVisible(id, visible) {
  const el = document.getElementById(id);
  if (el) el.style.display = visible ? '' : 'none';
}
function _applyVcbViewBtn() {
  const btn = document.getElementById('vcb-view-btn');
  if (!btn) return;
  const isList = _viewMode.video === 'list';
  btn.textContent = isList ? '⊞ Grid' : '☰ List';
  btn.title = isList ? 'Switch to grid view' : 'Switch to list view';
  // Re-sync sort-block visibility based on new view mode
  if (currentData) _setCbRightVisible('vcb-right', (currentData.files?.length || 0) > 0 && !isList);
}
function _sortedFiles(files) {
  const arr = files.slice();
  const direction = _videoSortDir === 'desc' ? -1 : 1;
  switch (_videoSort) {
    case 'folder':
      arr.sort((a,b) => {
        const r = (a.folder||'').localeCompare(b.folder||'') ||
          (a.displayName||a.name||'').localeCompare(b.displayName||b.name||'');
        return r * direction;
      });
      break;
    case 'duration':
      arr.sort((a,b) => ((Number(a.duration)||0) - (Number(b.duration)||0)) * direction);
      break;
    case 'year':
      arr.sort((a,b) => {
        const ya = _parseYear(a.name||'') || '0';
        const yb = _parseYear(b.name||'') || '0';
        const r = ya.localeCompare(yb) ||
          (a.displayName||a.name||'').localeCompare(b.displayName||b.name||'');
        return r * direction;
      });
      break;
    case 'progress':
      arr.sort((a,b) => ((Number(a.progress)||0) - (Number(b.progress)||0)) * direction);
      break;
    default:
      arr.sort((a,b) => (a.displayName||a.name||'').localeCompare(b.displayName||b.name||'') * direction);
      break;
  }
  return arr;
}
function _filteredFiles(files) {
  switch (_videoFilter) {
    case 'unwatched': return files.filter(f => !playedVideos.has(f.path) && (Number(f.progress)||0) < 0.95);
    case 'watched':   return files.filter(f => playedVideos.has(f.path) || (Number(f.progress)||0) >= 0.95);
    case 'fav':       return files.filter(f => favoriteVideos.has(f.path) || Boolean(f.favorite));
    case 'progress':  return files.filter(f => { const p = Number(f.progress)||0; return p > 0.02 && p < 0.95; });
    default:          return files;
  }
}
function _rerenderVideoFiles() {
  if (!_currentRawFiles.length && !_currentFolderRows.length) return;
  const filtered = _filteredFiles(_currentRawFiles);
  const sorted   = _sortedFiles(filtered);
  const listRows = _composeVideoListRows(sorted);
  const cnt = document.getElementById('vcb-count');
  if (cnt) cnt.textContent = sorted.length + ' / ' + _currentRawFiles.length + ' video(s)';
  _renderVideoFileRows(listRows);
}
function _formatDuration(secs) {
  if (!secs) return '';
  const s = Math.round(secs);
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  return h > 0
    ? h + ':' + String(m).padStart(2,'0') + ':' + String(sec).padStart(2,'0')
    : m + ':' + String(sec).padStart(2,'0');
}
function _formatSize(bytes) {
  if (!bytes) return '';
  if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(1) + ' GB';
  if (bytes >= 1048576)    return (bytes / 1048576).toFixed(0) + ' MB';
  return (bytes / 1024).toFixed(0) + ' KB';
}

/** Extract a 4-digit year (1900-2099) from a filename, checking the most common
 *  tagging conventions: (YYYY), [YYYY], .YYYY., or a bare 4-digit token. */
function _parseYear(name) {
  const m = name.match(/[(\[]((?:19|20)\d{2})[)\]]/) ||
            name.match(/\.((19|20)\d{2})\./) ||
            name.match(/\b((?:19|20)\d{2})\b/);
  return m ? m[1] : '';
}

function render(data, searching) {
  const bc = document.getElementById('breadcrumb');
  const countLine = document.getElementById('count-line');
  const back = document.getElementById('back-button');
  // Recent strip stays populated at all times — do not clear on navigation
  const canGoBack =
    !searching && (browseHistory.length > 0 || (data.parent != null && !data.isRoot));
  back.style.display = canGoBack ? 'block' : 'none';
  back.dataset.dir = !data.isRoot && data.parent != null && !searching ? data.parent : '';
  bc.innerHTML = '';
  const searchSource = searching ? _videoSearchResultSource(data) : '';
  if (searching) {
    const query = (data.query || '').trim();
    const searchLabel = searchSource && query
      ? `Search Results from <span class="video-search-source">${esc(searchSource)}</span> containing '<button class="radio-crumb-value" type="button" onclick="videoClearBreadcrumbToken('search')" title="Clear search">${esc(query)}</button>'`
      : 'Search results';
    bc.innerHTML +=
      '<a onclick="browse(null)">&#8962; Video Root</a><span> &rsaquo; </span><span class="crumb-current">' +
      searchLabel +
      '</span>';
  } else if (data.breadcrumbs && data.breadcrumbs.length) {
    bc.innerHTML += data.breadcrumbs
      .map((c, i) => {
        const sep = i > 0 ? '<span> &rsaquo; </span>' : '';
        const label = i === 0 ? '&#8962; Video Root' : esc(c.name);
        const isLast = i === data.breadcrumbs.length - 1;
        const cls = isLast ? ' class="crumb-current"' : '';
        const linkBadge =
          isLast && currentIsLinkedDir
            ? ' <span class="folder-link-badge" title="Navigated via library link">\uD83D\uDD17</span>'
            : '';
        return (
          sep +
          '<a' +
          cls +
          ' onclick="browse(\'' +
          c.dir +
          '\')">' +
          (isLast ? label + linkBadge : label) +
          '</a>'
        );
      })
      .join('');
  }
  if (typeof _setViewModeScope === 'function') {
    if (searching) {
      _setViewModeScope('video', 2, 'Search results');
    } else if (data.breadcrumbs && data.breadcrumbs.length) {
      const last = data.breadcrumbs[data.breadcrumbs.length - 1];
      _setViewModeScope('video', data.breadcrumbs.length, (last && last.name) || 'Video Root');
    } else {
      _setViewModeScope('video', 1, 'Video Root');
    }
  }
  _videoRenderBreadcrumbTokens(searching, data, searchSource);
  const videoFolderCount = data.folders?.length || 0;
  const videoFileCount = data.files?.length || 0;
  const videoCountText = searching
    ? `${_countWord(videoFolderCount, 'folder', 'folders')} and ${_countWordNoZero(videoFileCount, 'result', 'results')}`
    : `${_countWord(videoFolderCount, 'folder', 'folders')}, ${_countWordNoZero(videoFileCount, 'video', 'videos')}`;
  if (searching) {
    const txt = document.getElementById('count-text');
    if (txt) {
      if (data.hasMoreFiles) {
        txt.innerHTML = videoCountText + ', <a href="#" class="count-load-more" onclick="event.preventDefault();loadMoreFiles()">Load more</a>';
      } else {
        txt.textContent = videoCountText;
      }
    }
  } else {
    const txt = document.getElementById('count-text');
    if (txt) {
      if (data.hasMoreFiles) {
        txt.innerHTML = videoCountText + ', <a href="#" class="count-load-more" onclick="event.preventDefault();loadMoreFiles()">Load more</a>';
      } else {
        txt.textContent = videoCountText;
      }
    }
  }
  document.getElementById('view-toggle-music') &&
    (document.getElementById('view-toggle-music').style.display = 'none');
  // Show video command bar only when still in video mode — avoids overriding tab state
  // when an async browse response arrives after the user has switched to music/radio.
  if (currentMode === 'video') _applyVideoCommandBar(true);
  _applyViewToggleBtn('video');
  let html = '';
  _currentFolderRows = _mapVideoFoldersToListRows(data.folders, searching);

  _setCbRightVisible('vcb-right', data.files.length > 0 && _viewMode.video !== 'list');
  if (data.files.length || _currentFolderRows.length) {
    // Store raw files for filter/sort; render via helper
    _currentRawFiles = data.files || [];
    const filtered = _filteredFiles(_currentRawFiles);
    const sorted   = _sortedFiles(filtered);
    const cnt = document.getElementById('vcb-count');
    if (cnt) cnt.textContent = sorted.length + ' / ' + data.files.length + ' video(s)';
    html += '<div class="section-label" style="display:none">Videos</div>';
    html += '<div id="video-list-grid" class="movie-grid' + (_viewMode.video === 'list' ? ' list-view' : '') + '"></div>';
    // We'll populate the grid after inserting the HTML skeleton
  }
  if (!data.folders.length && !data.files.length) {
    if (data.allPathsInvalid) {
      html = '<div id="empty" class="empty-invalid-path">'
           + '<span class="empty-invalid-icon">&#128193;</span>'
           + '<span class="empty-invalid-title">No video library configured</span>'
           + '<span class="empty-invalid-sub">The configured video path is invalid or does not exist.<br>'
           + 'Go to <a onclick="location.href=\'/settings\'">Settings</a> to update the library path.</span>'
           + '</div>';
    } else {
      html = '<div id="empty">No subfolders or video files here.</div>';
    }
  }
  document.getElementById('browser').innerHTML = html;
  if (data.files.length || _currentFolderRows.length) {
    const sorted2 = _sortedFiles(_filteredFiles(data.files || []));
    const listRows2 = _composeVideoListRows(sorted2);
    _renderVideoFileRows(listRows2);
  }
  if (data.hasMoreFiles) {
    const shown = (data.files || []).length;
    const total = data.totalFiles || shown;
    const totalLabel = data.totalFilesIsEstimate ? '~' + total : total;
    document
      .getElementById('browser')
      .insertAdjacentHTML(
        'beforeend',
        '<button class="load-more-btn" onclick="loadMoreFiles()">Load more videos (' +
          shown +
          ' of ' +
          totalLabel +
          ')</button>'
      );
  }
  observeMovieCards();
  return; // early return — rest of old render body is replaced
}

function _renderVideoFileRows(files) {
  const grid = document.getElementById('video-list-grid');
  if (!grid) return;
  // Clear any stale selection when the file list is replaced
  _videoSelectionClear();
  const isList = _viewMode.video === 'list';
  grid.className = 'movie-grid' + (isList ? ' list-view' : '');

  const HEADER = isList && files.length
    ? '<div class="vlc-header-row">' +
        `<div class="vlc-h vlc-h-title sortable${_videoSort==='name'?' sort-active':''}" onclick="setVideoSort('name')" title="Sort by title">Title${_videoSort==='name'?(_videoSortDir==='asc'?' ▲':' ▼'):''}</div>` +
        `<div class="vlc-h vlc-h-progress sortable${_videoSort==='progress'?' sort-active':''}" onclick="setVideoSort('progress')" title="Sort by progress">Progress${_videoSort==='progress'?(_videoSortDir==='asc'?' ▲':' ▼'):''}</div>` +
        `<div class="vlc-h vlc-h-year sortable${_videoSort==='year'?' sort-active':''}" onclick="setVideoSort('year')" title="Sort by year">Year${_videoSort==='year'?(_videoSortDir==='asc'?' ▲':' ▼'):''}</div>` +
        '<div class="vlc-h vlc-h-ext">Format</div>' +
        `<div class="vlc-h vlc-h-duration sortable${_videoSort==='duration'?' sort-active':''}" onclick="setVideoSort('duration')" title="Sort by duration">Duration${_videoSort==='duration'?(_videoSortDir==='asc'?' ▲':' ▼'):''}</div>` +
        '<div class="vlc-h vlc-h-cb"></div>' +
      '</div>'
    : '';

  let html = HEADER;
  html += files
    .map((f, rowIndex) => {
      if (f.isFolderRow) {
        if (!isList) return _videoFolderCardHtml(f);

        const folderName = f.folderDisplayName || f.displayName || 'Folder';
        const folderYear = f.folderDisplayYear || '';
        const folderTypeText = f.isLink ? 'linked folder' : 'folder';
        const folderNameJs = jsStr(folderName);
        const folderDirJs = jsStr(f.folderDir || '');
        const searchFolderJs = jsStr(f.searchFolder || folderName);
        const virtualPathJs = jsStr(f.virtualPath || '');
        const linkBadgeInline = f.isLink ? ' <span class="folder-link-badge" title="Library link">🔗</span>' : '';
        const titleCol = '<div class="vlc-title"><span class="vlc-title-text"><span class="vlc-folder-emoji">&#128193;</span>' + esc(folderName) + linkBadgeInline + '</span></div>';
        const folderCtx = f.searching
          ? '_showFolderCtxMenu(event,\'' + folderDirJs + '\',\'' + searchFolderJs + '\',true)'
          : '_showFolderCtxMenu(event,\'' + folderDirJs + '\',\'' + folderNameJs + '\',false)';
        const action = f.searching
          ? 'searchLibrary(\'' + searchFolderJs + '\')'
          : 'browse(\'' + folderDirJs + '\',0,false,true,' + (f.isLink ? 'true' : 'false') + ',\'' + virtualPathJs + '\')';

        return '<div class="movie-card video-folder-row' + (f.isLink ? ' video-folder-row-link' : '') + (rowIndex % 2 === 1 ? ' alt-row' : '') + '" id="' + cardIdFor(f.rowKey) + '" data-path="' + esc(f.rowKey) + '" role="button" tabindex="0" aria-label="Open ' + folderTypeText + ' ' + esc(folderName) + '" onclick="' + action + '" onkeydown="activateKeyboardClick(event,this)" oncontextmenu="' + folderCtx + '">' +
          titleCol + '<div class="vlc-progress"></div><div class="vlc-year">' + esc(folderYear) + '</div><div class="vlc-ext"></div><div class="vlc-duration"></div><div class="vlc-cb"></div>' +
          '</div>';
      }

      if (f.watched && !playedVideos.has(f.path)) {
        playedVideos.add(f.path);
        savePlayedVideos();
      }
      const played    = playedVideos.has(f.path);
      const queued    = queuedVideos.has(f.path);
      if (f.favorite) favoriteVideos.add(f.path);
      const favorite  = favoriteVideos.has(f.path) || Boolean(f.favorite);
      const thumbUrl  = '/api/thumb?path=' + encodeURIComponent(f.path);
      const altRow    = rowIndex % 2 === 1 ? ' alt-row' : '';
      const isPlaying = f.path === playingPath;
      const displayName = f.displayName || f.name;
      const visualName = _videoVisualTitle(displayName);
      const linkPath = typeof f.linkPath === 'string' ? f.linkPath : '';
      const progress  = Number(f.progress) || 0;
      const progressPct = Math.max(0, Math.min(99, Math.round(progress * 100)));
      const cardClass = 'movie-card ' +
        (isPlaying ? 'playing ' : '') +
        (queued    ? 'queued '  : '') +
        (played    ? 'played '  : '') +
        (favorite  ? 'favorite ': '') +
        altRow;
      const action = isPlaying ? '' : ' onclick="onCardClick(event,\'' + f.path + '\',\'' + linkPath + '\')"';
      // ── column: watched pip ────────────────────────────────────────────────
      // watched state is indicated by the left border colour on the row (class 'played')
      // ── column: title (with inline actions on right) ──────────────────────
      const linkBadgeInline = f.isLink ? ' <span class="folder-link-badge" title="Library link">🔗</span>' : '';
      const inlineActions = isPlaying
        ? '<div class="vlc-inline-actions"><button class="stop-btn" onclick="stopPlayingCard(event,\'' + f.path + '\')">&#9632; Stop</button></div>'
        : '<div class="vlc-inline-actions">' +
            '<button class="primary-action" onclick="playCardAction(event,\'' + f.path + "','" + esc(f.name) + "','" + linkPath + '\')">&#9654; Play</button>' +
            '<button class="muted-action"   onclick="queueCardAction(event,\'' + f.path + '\')">' + (queued ? '&#8722; Unqueue' : '+ Queue') + '</button>' +
            '<button class="favorite-action" onclick="toggleFavoriteCard(event,\'' + f.path + '\')">' + (favorite ? '&#9733; Unfav' : '&#9734; Fav') + '</button>' +
            '<button class="muted-action"   onclick="toggleWatchedCard(event,\'' + f.path + '\')">' + (played ? '&#128064; Unwatch' : '&#10003; Watched') + '</button>' +
          '</div>';
      const stateBadges = isList
        ? '<span class="vlc-state-badges">' +
            (played ? '<span class="vlc-state-badge watched">Watched</span>' : '') +
            (favorite ? '<span class="vlc-state-badge favorite">Favorite</span>' : '') +
            (queued ? '<span class="vlc-state-badge queued">Queued</span>' : '') +
          '</span>'
        : '';
      const titleCol = '<div class="vlc-title"><span class="vlc-title-text">' + esc(visualName) + linkBadgeInline + '</span>' + stateBadges + inlineActions + '</div>';
      // ── column: folder ───────────────────────────────────────────────────
      const folderCol = '<div class="vlc-folder">' + esc(f.folder || '') + '</div>';
      // ── column: year (parsed from filename) ──────────────────────────────
      const year = _parseYear(f.name || '');
      const yearCol = '<div class="vlc-year">' + (year || '') + '</div>';
      // ── column: multi-select checkbox (list mode only) ──────────────────
      const cbCol = '<div class="vlc-cb"><input type="checkbox" class="vlc-select-cb" data-path="' + esc(f.path) + '" onclick="event.stopPropagation()" title="Select" aria-label="Select ' + esc(displayName) + '"/></div>';
      // ── column: format (file extension badge) ────────────────────────────
      const extText = f.ext || '';
      const extCol = '<div class="vlc-ext">' + (extText ? '<span class="vlc-ext-badge">' + esc(extText) + '</span>' : '') + '</div>';
      // ── column: duration ─────────────────────────────────────────────────
      const durCol = '<div class="vlc-duration">' + _formatDuration(Number(f.duration) || 0) + '</div>';
      // ── column: size ─────────────────────────────────────────────────────
      const sizeCol = '<div class="vlc-size">' + _formatSize(Number(f.sizeBytes) || 0) + '</div>';
      // ── column: progress (percentage text only) ───────────────────────────
      const progCol = '<div class="vlc-progress">' + (progressPct > 0 ? progressPct + '%' : '') + '</div>';
      // ── (actions now inline in titleCol — no separate actionsCol) ─────────
      const actionsCol = '';
      // ── grid-mode card overlay actions (hidden in list mode) ─────────────
      const cardActionsGrid = isPlaying ? '' :
        '<div class="card-actions">' +
          '<button class="primary-action" onclick="playCardAction(event,\'' + f.path + "','" + esc(f.name) + "','" + linkPath + '\')">Play</button>' +
          '<button class="muted-action"   onclick="queueCardAction(event,\'' + f.path + '\')">' + (queued ? 'Unqueue' : 'Queue') + '</button>' +
          '<button class="favorite-action" onclick="toggleFavoriteCard(event,\'' + f.path + '\')">'
            + (favorite ? '&#10084;&#xFE0E; Unfavorite' : '&#9825; Favorite') + '</button>' +
          '<button class="muted-action"   onclick="toggleWatchedCard(event,\'' + f.path + '\')">' + (played ? 'Unwatch' : 'Watched') + '</button>' +
        '</div>';
      const progressOverlay = progressPct > 0
        ? '<div class="progress-overlay"><div class="progress-fill" style="width:' + progressPct + '%"></div></div>'
        : '';
      const gridBadges = (queued  ? '<div class="queue-badge queued-badge">Queued</div>'   : '') +
                         (favorite ? '<div class="favorite-badge queued-badge">Favorite</div>' : '');

      return '<div class="' + cardClass +
        '" id="' + cardIdFor(f.path) +
        '" data-path="' + esc(f.path) +
        '" data-link-path="' + esc(linkPath) +
        '" role="button" tabindex="0" aria-label="Play ' + esc(displayName) +
        '" data-thumb="' + esc(thumbUrl) + '"' +
        action +
        ' onkeydown="activateKeyboardClick(event,this)"' +
        ' oncontextmenu="_ctxShow(event,\'video-file\',{path:\'' + esc(f.path) + '\',name:\'' + esc(displayName) + '\',linkPath:\'' + linkPath + '\',played:' + played + ',queued:' + queued + ',favorite:' + favorite + '})"' +
        ' onpointerdown="beginCardHold(event,\'' + f.path + '\')"' +
        ' onpointerup="endCardHold()" onpointercancel="endCardHold()" onpointerleave="endCardHold()">' +
        // List-mode columns (CSS grid)
        titleCol + progCol + yearCol + extCol + durCol + actionsCol + cbCol +
        // Grid-mode inner card (hidden in list mode)
        '<div class="movie-card-inner">' +
          '<div class="movie-title">' + esc(visualName) + '</div>' +
          gridBadges +
          cardActionsGrid +
        '</div>' +
        progressOverlay +
        '</div>';
    })
    .join('');
  grid.innerHTML = html;
  // Attach checkbox change handlers for multi-select
  grid.querySelectorAll('.vlc-select-cb').forEach(cb => {
    cb.addEventListener('change', (e) => {
      e.stopPropagation();
      const path = cb.dataset.path;
      if (path) _videoSelectionToggle(path);
    });
    // Prevent the click from bubbling to the card row
    cb.addEventListener('click', e => e.stopPropagation());
  });
  observeMovieCards();
  _scheduleDurationPatch(files.filter(f => !f.isFolderRow));
}
// Waits a short moment for the server's background probes to complete, then
// fetches any durations that were missing on initial render and patches them in.
let _durationPatchTimer = null;
function _scheduleDurationPatch(files) {
  if (_durationPatchTimer) clearTimeout(_durationPatchTimer);
  const missing = files.filter(f => !(Number(f.duration) > 0)).map(f => f.path);
  if (!missing.length) return;
  _durationPatchTimer = setTimeout(async () => {
    _durationPatchTimer = null;
    try {
      const res = await fetch('/api/durations', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(missing)
      });
      if (!res.ok) return;
      const map = await res.json(); // { encodedPath: durationSeconds, ... }
      for (const [encodedPath, dur] of Object.entries(map)) {
        if (!(dur > 0)) continue;
        // Update the raw data so re-renders have the value
        const raw = _currentRawFiles.find(f => f.path === encodedPath);
        if (raw) raw.duration = dur;
        // Patch the live DOM cell
        const card = document.getElementById(cardIdFor(encodedPath));
        if (card) {
          const cell = card.querySelector('.vlc-duration');
          if (cell) cell.textContent = _formatDuration(dur);
        }
      }
    } catch (_) { /* ignore */ }
  }, 2500);
}
function loadMoreFiles() {
  if (!currentData) return;
  const nextOffset = Number.isInteger(currentData.nextOffset) && currentData.nextOffset >= 0
    ? currentData.nextOffset
    : (currentData.files || []).length;
  if (currentData.query) searchLibrary(currentData.query, nextOffset, true);
  else browse(currentDir, nextOffset, true);
}
async function loadMusicRecent() {
  try {
    const res = await fetch('/api/music/recent');
    if (!res.ok) return [];
    const data = await res.json();
    return Array.isArray(data.files) ? data.files : [];
  } catch (e) {
    return [];
  }
}
function renderMusicRecent(files) {
  const strip = document.getElementById('music-recent-strip');
  const clearBtn = document.getElementById('music-recent-clear');
  if (!strip) return;
  strip.innerHTML = '';
  if (!files.length) {
    strip.style.display = 'none';
    if (clearBtn) clearBtn.style.display = 'none';
    return;
  }
  strip.style.display = '';
  if (clearBtn) clearBtn.style.display = '';
  strip.innerHTML = files.slice(0, 7).map((f) => {
    if (f.isPlaylist) {
      const { displayName, artist: parsedArtist } = _parsePlName(f.name || f.tagTitle || f.folder || 'Playlist');
      const albumForArt  = displayName;
      const artistForArt = (f.artist && f.artist.trim()) || parsedArtist || '';
      return (
        '<div class="vr-card vr-card-playlist" role="button" tabindex="0"' +
        ' data-recent-playlist-path="' + esc(f.path) + '"' +
        ' data-recent-playlist-name="' + esc(displayName) + '"' +
        ' data-plalbum="' + esc(albumForArt) + '"' +
        ' data-plartist="' + esc(artistForArt) + '"' +
        ' title="' + esc(displayName) + '"' +
        ' onkeydown="activateKeyboardClick(event,this)">' +
        '<div class="vr-thumb vr-thumb-placeholder vr-thumb-playlist">&#9835;</div>' +
        '<div class="vr-label">' + esc(displayName) + '</div>' +
        '<div class="vr-badge-overlay">PLAYLIST</div>' +
        '</div>'
      );
    }
    const title   = f.tagTitle ? f.tagTitle : _titleFromName(f.name);
    const durationSec = _musicQueueDurationSeconds(f);
    const pct     = Math.max(0, Math.min(99, Math.round((Number(f.progress) || 0) * 100)));
    const isCont  = pct > 0 && pct < 95;
    const hasCover = !!f.hasCover;
    const thumb   = hasCover ? '/api/music/cover?path=' + encodeURIComponent(f.path) : '';
    return (
      '<div class="vr-card" role="button" tabindex="0"' +
      ' data-recent-music-path="' + esc(f.path) + '"' +
      ' data-recent-music-title="' + esc(title) + '"' +
      ' title="' + esc(title) + '"' +
      ' oncontextmenu="_ctxShow(event,\'music-recent\',{path:\'' + esc(f.path) + '\',name:\'' + esc(title) + '\',durationSec:' + durationSec + '})"' +
      ' onkeydown="activateKeyboardClick(event,this)">' +
      (hasCover
        ? '<div class="vr-thumb" style="background-image:url(\'' + thumb + '\')"></div>'
        : '<div class="vr-thumb vr-thumb-placeholder">&#9835;</div>') +
      '<div class="vr-label">' + esc(title) + '</div>' +
      (isCont ? '<div class="vr-progress"><div class="vr-progress-fill" style="width:' + pct + '%"></div></div>' : '') +
      '</div>'
    );
  }).join('');
  // Wire clicks via delegation — navigate to folder then play, or relaunch playlist
  if (strip._recentMusicHandler) strip.removeEventListener('click', strip._recentMusicHandler);
  strip._recentMusicHandler = async (e) => {
    // Playlist card
    const plCard = e.target.closest('[data-recent-playlist-path]');
    if (plCard) {
      const encodedPath = plCard.dataset.recentPlaylistPath;
      const name = plCard.dataset.recentPlaylistName;
      if (currentMode !== 'music') switchMode('music', true);
      playMusicPlaylist(encodedPath, name, plCard);
      return;
    }
    // Regular track card
    const card = e.target.closest('[data-recent-music-path]');
    if (!card) return;
    const encodedPath = card.dataset.recentMusicPath;
    const title = card.dataset.recentMusicTitle;
    const path = decodeURIComponent(escape(atob(encodedPath)));
    const lastSlash = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
    const folder = lastSlash > 0 ? path.substring(0, lastSlash) : null;
    if (currentMode !== 'music') switchMode('music', true);
    await browseMusic(folder);
    await playMusic(encodedPath, title);
  };
  strip.addEventListener('click', strip._recentMusicHandler);
}
async function clearRecentMusic() {
  await fetch('/api/music/recent/clear', { method: 'POST' });
  renderMusicRecent([]);
}
async function clearRecentVideos() {
  await fetch('/api/recent/clear', { method: 'POST' });
  renderRecent([]);
}
function renderRecent(files) {
  const strip = document.getElementById('video-recent-strip');
  if (!strip) return;
  const clearBtn = document.getElementById('video-recent-clear');
  strip.innerHTML = '';
  if (!files.length) {
    strip.style.display = 'none';
    if (clearBtn) clearBtn.style.display = 'none';
    return;
  }
  strip.style.display = '';
  if (clearBtn) clearBtn.style.display = '';
  strip.innerHTML = files.slice(0, 5).map((f) => {
    const isCont  = Number(f.progress) > 0 && Number(f.progress) < 0.95;
    const pct     = Math.max(0, Math.min(99, Math.round((Number(f.progress) || 0) * 100)));
    const title   = f.displayName || f.name;
    const visualTitle = _videoVisualTitle(title);
    const thumb   = '/api/thumb?path=' + encodeURIComponent(f.path);
    return (
      '<div class="vr-card" role="button" tabindex="0"' +
      ' data-recent-video-path="' + esc(f.path) + '"' +
      ' data-recent-video-title="' + esc(title) + '"' +
      ' data-recent-video-link-path="' + esc(f.linkPath || '') + '"' +
      ' title="' + esc(visualTitle) + '"' +
      ' oncontextmenu="_ctxShow(event,\'video-recent\',{path:\'' + esc(f.path) + '\',name:\'' + esc(title) + '\',linkPath:\'' + esc(f.linkPath || '') + '\'})"' +
      ' onkeydown="activateKeyboardClick(event,this)">' +
      '<div class="vr-thumb" style="background-image:url(\'' + thumb + '\')"></div>' +
      '<div class="vr-label">' + esc(visualTitle) + '</div>' +
      (isCont ? '<div class="vr-progress"><div class="vr-progress-fill" style="width:' + pct + '%"></div></div>' : '') +
      '</div>'
    );
  }).join('');
  // Wire clicks via delegation — navigate to folder then play
  if (strip._recentVideoHandler) strip.removeEventListener('click', strip._recentVideoHandler);
  strip._recentVideoHandler = async (e) => {
    const card = e.target.closest('[data-recent-video-path]');
    if (!card) return;
    const encodedPath = card.dataset.recentVideoPath;
    const path = decodeURIComponent(escape(atob(encodedPath)));
    const lastSlash = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
    const rawFolder = lastSlash > 0 ? path.substring(0, lastSlash) : null;
    // browse() expects Base64-encoded path (server calls DecodePath on it)
    const folderArg = rawFolder ? btoa(unescape(encodeURIComponent(rawFolder))) : null;
    if (currentMode !== 'video') switchMode('video', true);
    if (isPlayLocal()) {
      const playback = play(
        encodedPath,
        card.dataset.recentVideoTitle,
        card.dataset.recentVideoLinkPath || ''
      );
      await browse(folderArg);
      await playback;
    } else {
      await browse(folderArg);
      await play(encodedPath, card.dataset.recentVideoTitle);
    }
  };
  strip.addEventListener('click', strip._recentVideoHandler);
}
function renderFavorites(files) {
  if (!files.length) return;
  const browser = document.getElementById('browser');
  const html =
    '<div class="section-label favorites-label">Favorites</div><div class="continue-grid recent-grid favorites-grid">' +
    files
      .slice(0, 8)
      .map((f) => renderProgressCard(f, false, true))
      .join('') +
    '</div>';
  browser.innerHTML = html + browser.innerHTML;
}
function renderProgressCard(f, isContinue, isFavoriteSection = false) {
  const thumbUrl = '/api/thumb?path=' + encodeURIComponent(f.path);
  const bg = 'data-thumb="' + esc(thumbUrl) + '"';
  const pct = Math.max(0, Math.min(99, Math.round((Number(f.progress) || 0) * 100)));
  const displayName = f.displayName || f.name;
  const visualName = _videoVisualTitle(displayName);
  const linkPath = typeof f.linkPath === 'string' ? f.linkPath : '';
  const queued = queuedVideos.has(f.path);
  const favorite = favoriteVideos.has(f.path) || Boolean(f.favorite);
  if (favorite) favoriteVideos.add(f.path);
  if (f.watched && !playedVideos.has(f.path)) {
    playedVideos.add(f.path);
    savePlayedVideos();
  }
  return (
    '<div class="movie-card ' +
    (isContinue ? 'continue-card ' : '') +
    (isFavoriteSection ? 'favorite-section-card ' : '') +
    (queued ? 'queued ' : '') +
    (favorite ? 'favorite ' : '') +
    'played" id="' +
    continueCardIdFor(f.path) +
    '" data-path="' +
    esc(f.path) +
    '" data-link-path="' +
    esc(linkPath) +
    '" role="button" tabindex="0" aria-label="Play ' +
    esc(displayName) +
    '" ' +
    bg +
    ' onclick="onCardClick(event,\'' +
    f.path +
    '\',\'' +
    linkPath +
    '\')" onkeydown="activateKeyboardClick(event,this)" onpointerdown="beginCardHold(event,\'' +
    f.path +
    '\')" onpointerup="endCardHold()" onpointercancel="endCardHold()" onpointerleave="endCardHold()">' +
    '<div class="movie-card-inner"><div class="movie-title">' +
    esc(visualName) +
    '</div>' +
    (isContinue ? '<div class="continue-badge queued-badge">▶ Continue</div>' : '') +
    (queued ? '<div class="queue-badge queued-badge">Queued</div>' : '') +
    (favorite ? '<div class="favorite-badge queued-badge">Favorite</div>' : '') +
    '<div class="movie-meta">' +
    (pct > 0 ? pct + '% • ' : '') +
    esc(f.folder || '') +
    '</div>' +
    '<div class="card-actions"><button class="primary-action" onclick="playCardAction(event,\'' +
    f.path +
    "','" +
    esc(displayName) +
    "','" +
    linkPath +
    '\')">Play</button><button class="muted-action" onclick="queueCardAction(event,\'' +
    f.path +
    '\')">' +
    (queued ? 'Unqueue' : 'Queue') +
    '</button><button class="favorite-action" onclick="toggleFavoriteCard(event,\'' +
    f.path +
    '\')">' +
    (favorite ? 'Unfavorite' : 'Favorite') +
    '</button><button class="muted-action" onclick="toggleWatchedCard(event,\'' +
    f.path +
    '\')">Unwatch</button></div>' +
    '</div>' +
    '<div class="progress-label">' +
    pct +
    '%</div><div class="progress-overlay"><div class="progress-fill" style="width:' +
    pct +
    '%"></div></div>' +
    '</div>'
  );
}
function activateKeyboardClick(event, element) {
  if (event.key !== 'Enter' && event.key !== ' ') return;
  event.preventDefault();
  element.click();
}
function toggleRecentSection(label, storageKey) {
  const grid = label.nextElementSibling;
  const chevron = label.querySelector('.recent-chevron');
  const open = grid.style.display === 'none';
  grid.style.display = open ? '' : 'none';
  if (chevron) chevron.textContent = open ? '▼' : '▶';
  if (storageKey) localStorage.setItem(storageKey, open ? '1' : '0');
}
function goBack() {
  currentIsLinkedDir = false;
  if (browseHistory.length > 0) {
    const prev = browseHistory.pop();
    browse(prev, 0, false, false);
  } else {
    const d = document.getElementById('back-button').dataset.dir;
    if (d) browse(d, 0, false, false);
  }
}
function _findCurrentVideoFile(path) {
  if (typeof _currentRawFiles !== 'undefined' && Array.isArray(_currentRawFiles)) {
    const file = _currentRawFiles.find((item) => item.path === path);
    if (file) return file;
  }
  if (typeof currentData !== 'undefined' && Array.isArray(currentData?.files)) {
    return currentData.files.find((item) => item.path === path) || null;
  }
  return null;
}

function _resolveVideoLinkPath(path, linkPath) {
  if (typeof linkPath === 'string' && linkPath) return linkPath;
  const file = _findCurrentVideoFile(path);
  return typeof file?.linkPath === 'string' ? file.linkPath : '';
}

function onCardClick(event, p, linkPath, name) {
  if (cardHoldOpened) {
    cardHoldOpened = false;
    event.preventDefault();
    event.stopPropagation();
    return;
  }
  // If at least one video is selected, row click toggles selection instead of playing
  if (_videoSelected.size > 0) {
    _videoSelectionToggle(p);
    return;
  }
  play(p, name, linkPath);
}
function beginCardHold(event, p) {
  if (!window.matchMedia('(pointer:coarse)').matches) return;
  clearTimeout(cardHoldTimer);
  cardHoldOpened = false;
  const targetCard = event.currentTarget;
  cardHoldTimer = setTimeout(() => {
    document
      .querySelectorAll('.movie-card.actions-open')
      .forEach((card) => card.classList.remove('actions-open'));
    if (targetCard) {
      targetCard.classList.add('actions-open');
      cardHoldOpened = true;
      haptic(18);
    }
  }, 520);
}
function endCardHold() {
  clearTimeout(cardHoldTimer);
  cardHoldTimer = null;
}
async function play(p, name, linkPath) {
  if (_localVideoHandoffPending) return;
  const currentFile = _findCurrentVideoFile(p);
  const title = name || currentFile?.displayName || currentFile?.name || '';
  if (isPlayLocal()) {
    if (_playLocalVideo(p, title, _resolveVideoLinkPath(p, linkPath), {
      resumePositionSeconds: Number(currentFile?.position),
      resumeDurationSeconds: Number(currentFile?.duration),
    }) && queuedVideos.has(p)) {
      void _consumeLocalVideoQueueItem(p);
    }
    return;
  }

  if (typeof _localVideoHasSource === 'function' && _localVideoHasSource()) {
    stopLocalVideo();
  }
  await _stopAllPlaybackForNewStart();

  playingPath = p;
  setStatus(title ? 'Playing: ' + title : 'Playing...');
  setPlayerPoster(p);
  updatePlayingCard(p);
  if (queuedVideos.has(p)) {
    await api('/api/queue/remove?path=' + encodeURIComponent(p));
    queuedVideos.delete(p);
    setQueuedCard(p, false);
  }
  await api('/api/video/play?path=' + encodeURIComponent(p));
  setTimeout(() => loadRecent().then((files) => renderRecent(files)), 300);
  startSse();
  await pollStatus();
}
function setPlayerPoster(p) {
  const bar = document.getElementById('now-playing-bar');
  if (!bar || !p) return;
  const thumb = '/api/thumb?path=' + encodeURIComponent(p);
  bar.style.background =
    'linear-gradient(135deg,rgba(13,13,26,.92),rgba(21,21,38,.88)),url(' + thumb + ') center/cover';
  const poster = document.getElementById('player-poster');
  if (poster) poster.style.backgroundImage = 'url(' + thumb + ')';
}
function closeCardActions(event) {
  const card = event?.target?.closest('.movie-card');
  if (card) card.classList.remove('actions-open');
}
async function playCardAction(event, p, name, linkPath) {
  event.stopPropagation();
  closeCardActions(event);
  await play(p, name, linkPath);
}
async function startOverCard(event, p, name) {
  event.stopPropagation();
  closeCardActions(event);
  await play(p, name);
  await api('/api/seek?pos=0');
}
async function queueCardAction(event, p) {
  event.stopPropagation();
  closeCardActions(event);
  haptic(10);
  if (queuedVideos.has(p)) {
    await removeQueueItem(p);
    return;
  }

  await api('/api/queue/add?path=' + encodeURIComponent(p));
  queuedVideos.add(p);
  setQueuedCard(p, true);
  updateQueueControls({
    queue: Array.from(queuedVideos).map((path) => ({
      path: path,
      title: path.split(/[\\/]/).pop() || path,
    })),
  });
  await pollStatus();
  setStatus('Added to queue.');
}
async function removeQueueItem(p) {
  haptic(8);
  await api('/api/queue/remove?path=' + encodeURIComponent(p));
  queuedVideos.delete(p);
  setQueuedCard(p, false);
  await pollStatus();
  setStatus('Removed from queue.');
}
async function moveQueueItem(p, direction) {
  haptic(6);
  await api(
    '/api/queue/move?path=' + encodeURIComponent(p) + '&direction=' + encodeURIComponent(direction)
  );
  await pollStatus();
}
async function clearQueue() {
  haptic(10);
  await api('/api/queue/clear');
  queuedVideos.clear();
  syncQueuedCards();
  updateQueueControls({ queue: [] });
  setStatus('Queue cleared.');
}
async function toggleFavoriteCard(event, p) {
  event.stopPropagation();
  closeCardActions(event);
  const favorite = !favoriteVideos.has(p);
  await api('/api/favorite?path=' + encodeURIComponent(p) + '&value=' + favorite);
  setFavoriteCard(p, favorite);
  setStatus(favorite ? 'Added to favorites.' : 'Removed from favorites.');
}
function setFavoriteCard(p, favorite) {
  if (favorite) favoriteVideos.add(p);
  else favoriteVideos.delete(p);
  document.querySelectorAll('[data-path="' + cssEscape(p) + '"]').forEach((card) => {
    card.classList.toggle('favorite', favorite);
    syncVideoStateBadges(card);
    syncVideoActionButtons(card);
    const inner = card.querySelector('.movie-card-inner');
    const existingBadge = card.querySelector('.favorite-badge');
    if (favorite && !existingBadge && inner) {
      const badge = document.createElement('div');
      badge.className = 'favorite-badge queued-badge';
      badge.textContent = 'Favorite';
      const stopButton = inner.querySelector('.stop-btn');
      inner.insertBefore(badge, stopButton || inner.querySelector('.card-actions'));
    } else if (!favorite && existingBadge) {
      existingBadge.remove();
    }
    if (!favorite && card.classList.contains('favorite-section-card')) {
      const grid = card.closest('.favorites-grid');
      const label = grid?.previousElementSibling;
      card.remove();
      if (grid && !grid.querySelector('.favorite-section-card')) {
        grid.remove();
        if (label?.classList.contains('favorites-label')) label.remove();
      }
    }
  });
}
async function toggleWatchedCard(event, p) {
  event.stopPropagation();
  closeCardActions(event);
  const target = event.currentTarget;
  const card = target?.closest('.movie-card');
  const linkPath = card?.dataset.linkPath || '';
  const shouldClear =
    playedVideos.has(p) ||
    Boolean(card?.classList.contains('played')) ||
    Boolean(target?.closest('.continue-card'));
  if (shouldClear) {
    const query = new URLSearchParams({ path: p });
    if (linkPath) query.set('linkPath', linkPath);
    await api('/api/history/clear?' + query.toString());
    unmarkPlayed(p, linkPath);
    setStatus('Resume position cleared.');
  } else {
    markPlayed(p, linkPath);
  }

  if (card) syncVideoActionButtons(card);
}
async function stopPlayingCard(event, p) {
  event.stopPropagation();
  if (p !== playingPath) return;
  await stop();
}
function updateStopBtn(isPlaying, hasQueue) {
  const btn = document.getElementById('stop-btn');
  if (!btn) return;
  btn.className = 'btn btn-stop';
  btn.innerHTML = '&#9632; STOP';
  btn.onclick = stop;
  btn.disabled = !isPlaying || Boolean(_localVideoHandoffPending);
}
async function playQueueStart() {
  if (_localVideoHandoffPending) return;
  if (!lastQueue.length) return;
  const first = lastQueue[0];
  setStatus('Playing next queued: ' + (first.title || 'Queued video'));
  if (isPlayLocal()) {
    const file = _findCurrentVideoFile(first.path);
    const started = _playLocalVideo(
      first.path,
      first.title || file?.displayName || file?.name || '',
      file?.linkPath || '',
      {
        skipServerCleanup: true,
        playbackEndBehavior: _localVideoState?.playbackEndBehavior || '',
        resumePositionSeconds: Number(file?.position),
        resumeDurationSeconds: Number(file?.duration),
      }
    );
    if (started) void _consumeLocalVideoQueueItem(first.path);
    return;
  }
  startSse();
  await api('/api/adjacent?direction=next');
  await pollStatus();
}
async function stop() {
  if (currentMode === 'live-tv' && typeof liveTvCancelPendingPlaybackStart === 'function') {
    liveTvCancelPendingPlaybackStart();
  }
  if (typeof _localVideoHasSource === 'function' && _localVideoHasSource()) {
    if (_localVideoHandoffPending) return;
    const stoppedPath = playingPath;
    playingPath = null;
    if (stoppedPath) updatePlayingCard(null, stoppedPath);
    stopLocalVideo();
    setStatus('Stopped.');
    await Promise.all([
      api('/api/stop'),
      fetch('/api/local-playing', { method: 'POST', body: 'false' }).catch((error) => {
        console.error('Could not clear Local Video playback state on the server.', error);
      }),
    ]);
    await pollStatus();
    return;
  }

  const stoppedPath = playingPath;
  playingPath = null;
  updatePlayingCard(null, stoppedPath);
  document.getElementById('now-playing-bar').style.background =
    'linear-gradient(135deg,#0d0d1a,#151526)';
  if (isPhoneRemoteOnly) applyPhonePlaybackState(false);
  else {
    applyDesktopDockedLayout(false);
    setPlayerBarVisible(false);
  }
  setStatus('Stopped.');
  await api('/api/stop');
}
async function api(url) {
  try {
    await fetch(url);
  } catch (e) {
    setStatus('Command failed: ' + e);
  }
}
function loadPlayedVideos() {
  const m = document.cookie.match(/(?:^|; )playedVideos=([^;]*)/);
  if (!m) return [];
  try {
    return JSON.parse(decodeURIComponent(m[1]));
  } catch (e) {
    return [];
  }
}
function savePlayedVideos() {
  const values = Array.from(playedVideos).slice(-1000);
  document.cookie =
    'playedVideos=' +
    encodeURIComponent(JSON.stringify(values)) +
    '; max-age=31536000; path=/; SameSite=Lax';
}
function markPlayed(p, linkPath = '', persist = true) {
  playedVideos.add(p);
  savePlayedVideos();
  if (persist) {
    const query = new URLSearchParams({ path: p, watched: 'true' });
    if (linkPath) query.set('linkPath', linkPath);
    api('/api/history/watched/set?' + query.toString());
  }
  for (const card of getMovieCards(p)) {
    card.classList.add('played');
    syncVideoStateBadges(card);
    syncVideoActionButtons(card);
  }
}
function unmarkPlayed(p, linkPath = '') {
  playedVideos.delete(p);
  savePlayedVideos();
  const query = new URLSearchParams({ path: p, watched: 'false' });
  if (linkPath) query.set('linkPath', linkPath);
  api('/api/history/watched/set?' + query.toString());
  for (const card of getMovieCards(p)) {
    card.classList.remove('played');
    syncVideoStateBadges(card);
    syncVideoActionButtons(card);
    if (card.id.startsWith('continue-card-')) {
      const grid = card.closest('.continue-grid');
      const label = grid?.previousElementSibling;
      card.remove();
      if (grid && !grid.querySelector('.movie-card')) {
        grid.remove();
        label?.remove();
      }
    }
  }
}
function findWatchedButton(card) {
  return Array.from(card.querySelectorAll('.card-actions button')).find((btn) =>
    String(btn.getAttribute('onclick') || '').includes('toggleWatchedCard')
  );
}
function syncVideoActionButtons(card) {
  const isQueued = card.classList.contains('queued');
  const isFavorite = card.classList.contains('favorite');
  const isWatched = card.classList.contains('played');

  card.querySelectorAll('button').forEach((button) => {
    const onclick = String(button.getAttribute('onclick') || '');
    const inline = Boolean(button.closest('.vlc-inline-actions'));

    if (onclick.includes('queueCardAction')) {
      button.textContent = inline
        ? (isQueued ? '− Unqueue' : '+ Queue')
        : (isQueued ? 'Unqueue' : 'Queue');
      return;
    }

    if (onclick.includes('toggleFavoriteCard')) {
      button.textContent = inline
        ? (isFavorite ? '★ Unfav' : '☆ Fav')
        : (isFavorite ? 'Unfavorite' : 'Favorite');
      return;
    }

    if (onclick.includes('toggleWatchedCard')) {
      button.textContent = inline
        ? (isWatched ? '👁 Unwatch' : '✓ Watched')
        : (isWatched ? 'Unwatch' : 'Watched');
    }
  });
}
function syncVideoStateBadges(card) {
  const title = card.querySelector('.vlc-title');
  if (!title) return;

  const watched = card.classList.contains('played');
  const favorite = card.classList.contains('favorite');
  const queued = card.classList.contains('queued');
  let badges = title.querySelector('.vlc-state-badges');

  if (!watched && !favorite && !queued) {
    badges?.remove();
    return;
  }

  if (!badges) {
    badges = document.createElement('span');
    badges.className = 'vlc-state-badges';
    const inlineActions = title.querySelector('.vlc-inline-actions');
    if (inlineActions) title.insertBefore(badges, inlineActions);
    else title.appendChild(badges);
  }

  badges.innerHTML =
    (watched ? '<span class="vlc-state-badge watched">Watched</span>' : '') +
    (favorite ? '<span class="vlc-state-badge favorite">Favorite</span>' : '') +
    (queued ? '<span class="vlc-state-badge queued">Queued</span>' : '');
}
function updateCardProgress(filePath, position, duration) {
  if (!filePath || !(duration > 0)) return;
  const pct = Math.max(0, Math.min(99, Math.round((position / duration) * 100)));
  for (const card of getMovieCards(filePath)) {
    let overlay = card.querySelector('.progress-overlay');
    let label = card.querySelector('.progress-label');
    if (pct > 0) {
      if (!overlay) {
        overlay = document.createElement('div');
        overlay.className = 'progress-overlay';
        const fill = document.createElement('div');
        fill.className = 'progress-fill';
        overlay.appendChild(fill);
        card.appendChild(overlay);
      }
      overlay.querySelector('.progress-fill').style.width = pct + '%';
      if (!label) {
        label = document.createElement('div');
        label.className = 'progress-label';
        card.appendChild(label);
      }
      label.textContent = pct + '%';
    } else {
      overlay?.remove();
      label?.remove();
    }
  }
}
function updatePlayingCard(newPath, oldPath) {
  const paths = [oldPath, playingPath, newPath].filter(Boolean);
  document.querySelectorAll('.movie-card.playing').forEach((c) => {
    if (c.dataset.path) paths.push(c.dataset.path);
  });
  for (const p of new Set(paths)) {
    for (const card of getMovieCards(p)) {
      const isActive = p === newPath;
      const linkPath = card.dataset.linkPath || '';
      card.classList.toggle('playing', isActive);
      card.classList.remove('actions-open');
      card.classList.toggle('played', !isActive && playedVideos.has(p));
      syncVideoStateBadges(card);
      card.onclick = isActive ? null : (event) => onCardClick(event, p, linkPath);
      // Grid-mode overlay actions
      const actions = card.querySelector('.card-actions');
      if (actions) actions.style.display = isActive ? 'none' : '';
      // Grid-mode stop button (inside .movie-card-inner)
      const existingStopInner = card.querySelector('.movie-card-inner .stop-btn');
      if (isActive && !existingStopInner) {
        const btn = document.createElement('button');
        btn.className = 'stop-btn';
        btn.innerHTML = '&#9632; STOP';
        btn.onclick = (e) => stopPlayingCard(e, p);
        card.querySelector('.movie-card-inner')?.appendChild(btn);
      } else if (!isActive && existingStopInner) {
        existingStopInner.remove();
      }
      // List-mode inline actions (inside title column): swap to stop button when playing
      const vlcInlineActions = card.querySelector('.vlc-inline-actions');
      if (vlcInlineActions) {
        const ep = p.replace(/'/g, "\\'");
        if (isActive) {
          vlcInlineActions.innerHTML = '<button class="stop-btn" onclick="stopPlayingCard(event,\'' + ep + '\')">&#9632; Stop</button>';
        } else {
          const isQueued  = card.classList.contains('queued');
          const isFav     = card.classList.contains('favorite');
          const isWatched = card.classList.contains('played');
          const fname = esc(card.getAttribute('aria-label') || '').replace(/^Play /, '');
          vlcInlineActions.innerHTML =
            '<button class="primary-action"  onclick="playCardAction(event,\'' + ep + "','" + fname + "','" + linkPath + '\')">&#9654; Play</button>' +
            '<button class="muted-action"    onclick="queueCardAction(event,\'' + ep + '\')">' + (isQueued ? '&#8722; Unqueue' : '+ Queue') + '</button>' +
            '<button class="favorite-action" onclick="toggleFavoriteCard(event,\'' + ep + '\')">' + (isFav ? '&#9733; Unfav' : '&#9734; Fav') + '</button>' +
            '<button class="muted-action"    onclick="toggleWatchedCard(event,\'' + ep + '\')">' + (isWatched ? '&#128064; Unwatch' : '&#10003; Watched') + '</button>';
        }
      }
      // List-mode actions column: rebuild when stopping so the four buttons reappear
      const vlcActions = card.querySelector('.vlc-actions');
      if (vlcActions) {
        if (isActive) {
          vlcActions.innerHTML = '<button class="stop-btn" onclick="stopPlayingCard(event,\'' + p + '\')">&#9632;</button>';
          vlcActions.classList.remove('card-list-actions');
        } else {
          const isQueued   = card.classList.contains('queued');
          const isFav      = card.classList.contains('favorite');
          const isWatched  = card.classList.contains('played');
          const ep = p.replace(/'/g, "\\'");
          const fname = esc(card.getAttribute('aria-label') || '').replace(/^Play /, '');
          vlcActions.classList.add('card-list-actions');
          vlcActions.innerHTML =
            '<button class="primary-action"  onclick="playCardAction(event,\'' + ep + "','" + fname + "','" + linkPath + '\')">&#9654;</button>' +
            '<button class="muted-action"    onclick="queueCardAction(event,\'' + ep + '\')">' + (isQueued ? '&#8722;Q' : '+Q') + '</button>' +
            '<button class="favorite-action" onclick="toggleFavoriteCard(event,\'' + ep + '\')">' + (isFav ? '&#9733;' : '&#9734;') + '</button>' +
            '<button class="muted-action"    onclick="toggleWatchedCard(event,\'' + ep + '\')">' + (isWatched ? '&#128064;' : '&#10003;') + '</button>';
        }
      }
    }
  }
}
