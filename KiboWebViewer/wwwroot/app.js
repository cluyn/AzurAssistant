(() => {
  const authView = document.getElementById('auth-view');
  const appView = document.getElementById('app-view');
  const loginForm = document.getElementById('login-form');
  const passwordInput = document.getElementById('current-password');
  const togglePasswordBtn = document.getElementById('toggle-password');
  const authError = document.getElementById('auth-error');
  const loginSubmit = document.getElementById('login-submit');

  const livePill = document.getElementById('live-pill');
  const liveLabel = document.getElementById('live-label');
  const refreshBtn = document.getElementById('refresh-btn');
  const logoutBtn = document.getElementById('logout-btn');
  const summaryText = document.getElementById('summary-text');
  const updatedTime = document.getElementById('updated-time');
  const dateBar = document.getElementById('date-bar');
  const emptyState = document.getElementById('empty-state');
  const cardsList = document.getElementById('cards-list');

  const lightbox = document.getElementById('lightbox');
  const lightboxTitle = document.getElementById('lightbox-title');
  const lightboxSubtitle = document.getElementById('lightbox-subtitle');
  const lightboxClose = document.getElementById('lightbox-close');
  const lightboxStage = document.getElementById('lightbox-stage');
  const lightboxImg = document.getElementById('lightbox-img');
  const lightboxSpinner = document.getElementById('lightbox-spinner');
  const lightboxPairTabs = document.getElementById('lightbox-pair-tabs');
  const lbZoomReset = document.getElementById('lb-zoom-reset');
  const lbRawLink = document.getElementById('lb-raw-link');
  const lbPrev = document.getElementById('lb-prev');
  const lbNext = document.getElementById('lb-next');

  let selectedDate = null;
  let currentData = { dates: [], cards: [], totalCount: 0 };
  let eventSource = null;
  let fallbackPollTimer = null;
  let activeCardIndex = -1;
  let activePicIndex = 0;

  // Lightbox zoom/pan state
  let zoom = 1;
  let panX = 0;
  let panY = 0;
  const activePointers = new Map();
  let pinchStartDist = 0;
  let pinchStartZoom = 1;
  let dragStartX = 0;
  let dragStartY = 0;
  let dragOriginX = 0;
  let dragOriginY = 0;
  let lastTapAt = 0;

  function setLiveState(state, label) {
    livePill.dataset.state = state;
    liveLabel.textContent = label;
  }

  function showAuth(message = '') {
    disconnectLive();
    if (lightbox.open) lightbox.close();
    appView.hidden = true;
    authView.hidden = false;
    if (message) {
      authError.textContent = message;
      authError.hidden = false;
    } else {
      authError.hidden = true;
    }
    passwordInput.focus();
  }

  function showApp() {
    authView.hidden = true;
    appView.hidden = false;
    loadCards();
    connectLive();
  }

  togglePasswordBtn.addEventListener('click', () => {
    const show = passwordInput.type === 'password';
    passwordInput.type = show ? 'text' : 'password';
    togglePasswordBtn.textContent = show ? '隐藏' : '显示';
    togglePasswordBtn.setAttribute('aria-pressed', String(show));
    togglePasswordBtn.setAttribute('aria-label', show ? '隐藏密码' : '显示密码');
    passwordInput.focus();
  });

  loginForm.addEventListener('submit', async (e) => {
    e.preventDefault();
    authError.hidden = true;
    loginSubmit.disabled = true;
    loginSubmit.textContent = '验证中…';
    try {
      const resp = await fetch('/api/auth/login', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'same-origin',
        body: JSON.stringify({ password: passwordInput.value }),
      });
      const data = await resp.json().catch(() => ({}));
      if (!resp.ok) {
        authError.textContent = data.message || '解锁失败，请重试。';
        authError.hidden = false;
        passwordInput.select();
        return;
      }
      passwordInput.value = '';
      showApp();
    } catch {
      authError.textContent = '无法连接服务器，请检查网络后重试。';
      authError.hidden = false;
    } finally {
      loginSubmit.disabled = false;
      loginSubmit.textContent = '解锁查看记录';
    }
  });

  logoutBtn.addEventListener('click', async () => {
    try {
      await fetch('/api/auth/logout', { method: 'POST', credentials: 'same-origin' });
    } catch {}
    showAuth('');
  });

  refreshBtn.addEventListener('click', () => loadCards(true));

  async function loadCards(animate = false) {
    if (animate) refreshBtn.classList.add('spinning');
    try {
      const qs = selectedDate ? `?date=${encodeURIComponent(selectedDate)}` : '';
      const resp = await fetch(`/api/cards${qs}`, { credentials: 'same-origin', cache: 'no-store' });
      if (resp.status === 401) {
        showAuth('登录状态已失效，请重新输入密码。');
        return;
      }
      if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
      const data = await resp.json();
      currentData = data;
      renderDates(data);
      renderCards(data);
      const shownCount = data.cards.length;
      summaryText.textContent = selectedDate
        ? `${selectedDate} · ${shownCount} 条记录`
        : `共 ${data.totalCount} 条特殊奇波记录`;
      updatedTime.textContent = `更新于 ${data.serverTime.slice(11)}`;
    } catch {
      setLiveState('offline', '连接异常');
    } finally {
      if (animate) setTimeout(() => refreshBtn.classList.remove('spinning'), 300);
    }
  }

  function renderDates(data) {
    const frag = document.createDocumentFragment();
    const makeChip = (label, count, value) => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'chip';
      btn.setAttribute('aria-pressed', String(selectedDate === value));
      const text = document.createElement('span');
      text.textContent = label;
      const badge = document.createElement('span');
      badge.className = 'chip-count';
      badge.textContent = String(count);
      btn.append(text, badge);
      btn.addEventListener('click', () => {
        if (selectedDate === value) return;
        selectedDate = value;
        loadCards();
      });
      return btn;
    };

    frag.append(makeChip('全部', data.totalCount, null));
    for (const d of data.dates) {
      frag.append(makeChip(d.date, d.count, d.date));
    }
    dateBar.replaceChildren(frag);
  }

  function renderCards(data) {
    if (!data.cards.length) {
      emptyState.hidden = false;
      cardsList.replaceChildren();
      return;
    }
    emptyState.hidden = true;
    const frag = document.createDocumentFragment();

    data.cards.forEach((card, cardIdx) => {
      const article = document.createElement('article');
      article.className = cardIdx >= 4 ? 'kibo-card card-deferred' : 'kibo-card';

      const head = document.createElement('div');
      head.className = 'card-head';

      const titleRow = document.createElement('div');
      titleRow.className = 'card-title-row';

      const h2 = document.createElement('h2');
      h2.className = 'card-name';
      h2.textContent = card.name;
      titleRow.append(h2);

      if (cardIdx === 0 && !selectedDate) {
        const badge = document.createElement('span');
        badge.className = 'badge-latest';
        badge.textContent = '最新';
        titleRow.append(badge);
      }

      const time = document.createElement('time');
      time.className = 'card-time';
      time.textContent = card.timestamp;
      head.append(titleRow, time);

      const grid = document.createElement('div');
      grid.className = 'shots-grid';
      grid.dataset.count = String(card.pictures.length);

      card.pictures.forEach((pic, picIdx) => {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'shot-btn';
        btn.setAttribute('aria-label', `放大查看 ${card.name} ${pic.label || '截图'}`);

        const media = document.createElement('div');
        media.className = 'shot-media';

        const img = document.createElement('img');
        img.src = pic.thumbUrl;
        img.alt = `${card.name} ${pic.label || ''}`.trim();
        img.decoding = 'async';
        if (cardIdx >= 2) {
          img.loading = 'lazy';
        } else if (cardIdx === 0 && picIdx === 0) {
          img.fetchPriority = 'high';
        }
        media.append(img);

        const caption = document.createElement('span');
        caption.className = 'shot-caption';
        caption.textContent = pic.label || '截图';

        btn.append(media, caption);
        btn.addEventListener('click', () => openLightbox(cardIdx, picIdx));
        grid.append(btn);
      });

      article.append(head, grid);
      frag.append(article);
    });

    cardsList.replaceChildren(frag);
  }

  function connectLive() {
    disconnectLive();
    setLiveState('connecting', '连接中');

    if ('EventSource' in window) {
      eventSource = new EventSource('/api/events', { withCredentials: true });
      eventSource.addEventListener('ready', () => setLiveState('online', '实时同步'));
      eventSource.addEventListener('update', () => loadCards());
      eventSource.onerror = () => {
        setLiveState('connecting', '重连中');
      };
    }

    // Lightweight visibility-aware fallback poll every 30s
    fallbackPollTimer = setInterval(() => {
      if (!document.hidden && !appView.hidden) loadCards();
    }, 30000);
  }

  function disconnectLive() {
    if (eventSource) {
      eventSource.close();
      eventSource = null;
    }
    if (fallbackPollTimer) {
      clearInterval(fallbackPollTimer);
      fallbackPollTimer = null;
    }
  }

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && !appView.hidden) {
      loadCards();
    }
  });

  // ---------- Lightbox with Pinch-to-Zoom & Pan ----------
  function resetZoom() {
    zoom = 1;
    panX = 0;
    panY = 0;
    applyTransform();
  }

  function applyTransform() {
    lightboxImg.style.transform = `translate3d(${panX}px, ${panY}px, 0) scale(${zoom})`;
    lbZoomReset.hidden = zoom <= 1.02;
    lbZoomReset.textContent = `${Math.round(zoom * 100)}%`;
  }

  function openLightbox(cardIdx, picIdx) {
    activeCardIndex = cardIdx;
    activePicIndex = picIdx;
    renderLightbox();
    if (!lightbox.open) lightbox.showModal();
  }

  function renderLightbox() {
    const card = currentData.cards[activeCardIndex];
    if (!card) return;
    const pic = card.pictures[activePicIndex] || card.pictures[0];
    if (!pic) return;

    resetZoom();
    lightboxTitle.textContent = `${card.name}${pic.label ? ' · ' + pic.label : ''}`;
    lightboxSubtitle.textContent = card.timestamp;
    lbRawLink.href = pic.rawUrl;
    lbPrev.disabled = activeCardIndex <= 0;
    lbNext.disabled = activeCardIndex >= currentData.cards.length - 1;

    lightboxSpinner.hidden = false;
    lightboxImg.onload = () => { lightboxSpinner.hidden = true; };
    lightboxImg.onerror = () => { lightboxSpinner.hidden = true; };
    lightboxImg.src = pic.viewUrl;
    lightboxImg.alt = lightboxTitle.textContent;

    const tabsFrag = document.createDocumentFragment();
    card.pictures.forEach((item, idx) => {
      const tab = document.createElement('button');
      tab.type = 'button';
      tab.role = 'tab';
      tab.className = 'lb-btn';
      tab.textContent = item.label || `图 ${idx + 1}`;
      tab.setAttribute('aria-selected', String(idx === activePicIndex));
      tab.addEventListener('click', () => {
        if (activePicIndex === idx) return;
        activePicIndex = idx;
        renderLightbox();
      });
      tabsFrag.append(tab);
    });
    lightboxPairTabs.replaceChildren(tabsFrag);
  }

  lightboxClose.addEventListener('click', () => lightbox.close());
  lbZoomReset.addEventListener('click', resetZoom);
  lbPrev.addEventListener('click', () => {
    if (activeCardIndex > 0) {
      activeCardIndex--;
      activePicIndex = Math.min(activePicIndex, (currentData.cards[activeCardIndex]?.pictures.length || 1) - 1);
      renderLightbox();
    }
  });
  lbNext.addEventListener('click', () => {
    if (activeCardIndex < currentData.cards.length - 1) {
      activeCardIndex++;
      activePicIndex = Math.min(activePicIndex, (currentData.cards[activeCardIndex]?.pictures.length || 1) - 1);
      renderLightbox();
    }
  });

  // Mandatory Safari fallback for <dialog closedby="any">
  if (!('closedBy' in HTMLDialogElement.prototype)) {
    lightbox.addEventListener('click', (event) => {
      if (event.target !== lightbox) return;
      const rect = lightbox.getBoundingClientRect();
      const inside = rect.top <= event.clientY && event.clientY <= rect.top + rect.height
        && rect.left <= event.clientX && event.clientX <= rect.left + rect.width;
      if (!inside) lightbox.close();
    });
  }

  lightbox.addEventListener('close', () => {
    activePointers.clear();
    resetZoom();
  });

  // Pointer pinch-zoom, drag-pan & double-tap zoom
  lightboxStage.addEventListener('pointerdown', (e) => {
    if (e.target !== lightboxStage && e.target !== lightboxImg) return;
    lightboxStage.setPointerCapture(e.pointerId);
    activePointers.set(e.pointerId, { x: e.clientX, y: e.clientY });

    if (activePointers.size === 1) {
      const now = Date.now();
      if (now - lastTapAt < 280) {
        if (zoom > 1.2) resetZoom();
        else { zoom = 2.4; panX = 0; panY = 0; applyTransform(); }
        lastTapAt = 0;
        return;
      }
      lastTapAt = now;
      dragStartX = e.clientX;
      dragStartY = e.clientY;
      dragOriginX = panX;
      dragOriginY = panY;
    } else if (activePointers.size === 2) {
      const pts = [...activePointers.values()];
      pinchStartDist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
      pinchStartZoom = zoom;
    }
  });

  lightboxStage.addEventListener('pointermove', (e) => {
    if (!activePointers.has(e.pointerId)) return;
    activePointers.set(e.pointerId, { x: e.clientX, y: e.clientY });

    if (activePointers.size === 2) {
      const pts = [...activePointers.values()];
      const dist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
      if (pinchStartDist > 0) {
        zoom = Math.max(1, Math.min(5, pinchStartZoom * (dist / pinchStartDist)));
        if (zoom <= 1.01) { panX = 0; panY = 0; }
        applyTransform();
      }
    } else if (activePointers.size === 1 && zoom > 1.02) {
      panX = dragOriginX + (e.clientX - dragStartX);
      panY = dragOriginY + (e.clientY - dragStartY);
      applyTransform();
    }
  });

  function releasePointer(e) {
    activePointers.delete(e.pointerId);
    if (activePointers.size === 1) {
      const [only] = activePointers.values();
      dragStartX = only.x;
      dragStartY = only.y;
      dragOriginX = panX;
      dragOriginY = panY;
    }
  }
  lightboxStage.addEventListener('pointerup', releasePointer);
  lightboxStage.addEventListener('pointercancel', releasePointer);

  lightboxStage.addEventListener('wheel', (e) => {
    e.preventDefault();
    const factor = e.deltaY < 0 ? 1.18 : 1 / 1.18;
    zoom = Math.max(1, Math.min(5, zoom * factor));
    if (zoom <= 1.01) { panX = 0; panY = 0; }
    applyTransform();
  }, { passive: false });

  // Bootstrap: check session
  (async () => {
    try {
      const resp = await fetch('/api/auth/status', { credentials: 'same-origin', cache: 'no-store' });
      const data = await resp.json();
      if (data.authenticated) showApp();
      else showAuth();
    } catch {
      showAuth('无法连接服务，请稍后刷新。');
    }
  })();
})();
