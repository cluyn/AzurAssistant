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
  const statusFilterEl = document.getElementById('status-filter');
  const statusButtons = [...statusFilterEl.querySelectorAll('.seg-btn')];
  const countUncaughtEl = document.getElementById('count-uncaught');
  const countAllEl = document.getElementById('count-all');
  const countCaughtEl = document.getElementById('count-caught');
  const dateBar = document.getElementById('date-bar');
  const emptyState = document.getElementById('empty-state');
  const emptyTitle = document.getElementById('empty-title');
  const emptyDesc = document.getElementById('empty-desc');
  const cardsList = document.getElementById('cards-list');

  const errorToast = document.getElementById('error-toast');
  const errorToastText = document.getElementById('error-toast-text');
  const errorToastClose = document.getElementById('error-toast-close');
  const srAnnouncer = document.getElementById('sr-announcer');

  const lightbox = document.getElementById('lightbox');
  const lightboxTitle = document.getElementById('lightbox-title');
  const lightboxSubtitle = document.getElementById('lightbox-subtitle');
  const lightboxClose = document.getElementById('lightbox-close');
  const lightboxStage = document.getElementById('lightbox-stage');
  const lightboxImg = document.getElementById('lightbox-img');
  const lightboxSpinner = document.getElementById('lightbox-spinner');
  const lightboxError = document.getElementById('lightbox-error');
  const lightboxPairTabs = document.getElementById('lightbox-pair-tabs');
  const lbCatchBtn = document.getElementById('lb-catch-btn');
  const lbZoomReset = document.getElementById('lb-zoom-reset');
  const lbRawLink = document.getElementById('lb-raw-link');
  const lbPrev = document.getElementById('lb-prev');
  const lbNext = document.getElementById('lb-next');

  const supportsPopover = Object.hasOwn(HTMLElement.prototype, 'popover');

  let selectedDate = null;
  let statusFilter = 'all'; // 'all' | 'uncaught' | 'caught'
  let currentData = { dates: [], cards: [], totalCount: 0, uncaughtCount: 0, caughtCount: 0, serverTime: '' };
  let eventSource = null;
  let fallbackPollTimer = null;

  // Per-card optimistic state & race protection
  const cardReqSeq = new Map();
  const pendingToggles = new Map(); // cardId -> { caught, caughtAt, seq }

  // Lightbox navigation tracks card IDs so filtering/SSE never causes jumps
  let activeCardId = null;
  let activePicIndex = 0;
  let lightboxNavIds = [];
  let loadedLightboxSrc = '';

  // Toast timer & focus management
  let toastTimer = null;
  let lastToastTrigger = null;
  let lightboxErrorTimer = null;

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

  function createSvgIcon(caught) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', '0 0 20 20');
    svg.setAttribute('width', '16');
    svg.setAttribute('height', '16');
    svg.setAttribute('fill', 'none');
    svg.setAttribute('stroke', 'currentColor');
    svg.setAttribute('stroke-width', '2.1');
    svg.setAttribute('stroke-linecap', 'round');
    svg.setAttribute('stroke-linejoin', 'round');
    svg.setAttribute('aria-hidden', 'true');

    if (caught) {
      const check = document.createElementNS('http://www.w3.org/2000/svg', 'polyline');
      check.setAttribute('points', '4.5 10.5 8.2 14.2 15.8 6.4');
      svg.append(check);
    } else {
      const circle = document.createElementNS('http://www.w3.org/2000/svg', 'circle');
      circle.setAttribute('cx', '10');
      circle.setAttribute('cy', '10');
      circle.setAttribute('r', '6.5');
      svg.append(circle);
    }
    return svg;
  }

  function applyCatchButtonState(btn, card, context) {
    const caught = Boolean(card.caught);
    btn.classList.toggle('is-caught', caught);
    btn.setAttribute('aria-pressed', String(caught));

    const iconSlot = btn.querySelector('.catch-icon');
    const labelSlot = btn.querySelector('.catch-label');

    if (context === 'lightbox') {
      if (iconSlot) {
        iconSlot.hidden = false;
        iconSlot.replaceChildren(createSvgIcon(caught));
      }
      const visibleText = caught ? '取消已抓' : '标记已抓';
      if (labelSlot) labelSlot.textContent = visibleText;
      btn.setAttribute('aria-label', `${visibleText} ${card.name}`);
    } else {
      if (caught) {
        if (iconSlot) {
          iconSlot.hidden = true;
          iconSlot.replaceChildren();
        }
        if (labelSlot) {
          const textNode = document.createTextNode('已抓 ');
          const check = document.createElement('span');
          check.className = 'catch-check';
          check.setAttribute('aria-hidden', 'true');
          check.textContent = '✓';
          labelSlot.replaceChildren(textNode, check);
        }
        btn.setAttribute('aria-label', `已抓 ${card.name} ${card.time}`);
      } else {
        if (iconSlot) {
          iconSlot.hidden = false;
          iconSlot.replaceChildren(createSvgIcon(false));
        }
        if (labelSlot) labelSlot.textContent = '标记已抓';
        btn.setAttribute('aria-label', `标记已抓 ${card.name} ${card.time}`);
      }
    }
  }

  function announceStatus(message) {
    if (!message) return;
    if (typeof document.ariaNotify === 'function') {
      document.ariaNotify(message);
      return;
    }
    srAnnouncer.textContent = '';
    requestAnimationFrame(() => {
      srAnnouncer.textContent = message;
    });
  }

  function isToastOpen() {
    if (supportsPopover) {
      try {
        return errorToast.matches(':popover-open');
      } catch {
        return false;
      }
    }
    return errorToast.classList.contains('toast-fallback-open');
  }

  function hideErrorToast(restoreFocus = false) {
    clearTimeout(toastTimer);
    toastTimer = null;
    const wasFocusedInside = errorToast.contains(document.activeElement);

    if (supportsPopover) {
      if (isToastOpen()) {
        try { errorToast.hidePopover(); } catch {}
      }
    } else {
      errorToast.classList.remove('toast-fallback-open');
    }

    if (restoreFocus && wasFocusedInside && lastToastTrigger && lastToastTrigger.isConnected) {
      lastToastTrigger.focus();
    }
    lastToastTrigger = null;
  }

  function scheduleToastAutoHide() {
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => {
      if (errorToast.contains(document.activeElement)) return;
      hideErrorToast(false);
    }, 5500);
  }

  function showErrorToast(message, triggerEl = null) {
    // Do not surface background toasts while modal <dialog> is open; show inline alert inside lightbox instead.
    if (lightbox.open) {
      showLightboxError(message);
      return;
    }

    clearTimeout(toastTimer);
    lastToastTrigger = triggerEl || (document.activeElement instanceof HTMLElement ? document.activeElement : null);
    errorToastText.textContent = message;

    if (supportsPopover) {
      try {
        if (!isToastOpen()) errorToast.showPopover();
      } catch {
        errorToast.classList.add('toast-fallback-open');
      }
    } else {
      errorToast.classList.add('toast-fallback-open');
    }

    announceStatus(message);
    scheduleToastAutoHide();
  }

  function clearLightboxError() {
    clearTimeout(lightboxErrorTimer);
    lightboxErrorTimer = null;
    lightboxError.hidden = true;
    lightboxError.textContent = '';
  }

  function showLightboxError(message) {
    clearTimeout(lightboxErrorTimer);
    lightboxError.textContent = message;
    lightboxError.hidden = false;
    lightboxErrorTimer = setTimeout(clearLightboxError, 5500);
  }

  errorToastClose.addEventListener('click', () => {
    hideErrorToast(true);
  });

  errorToast.addEventListener('toggle', (e) => {
    if (e.newState === 'closed') {
      clearTimeout(toastTimer);
      toastTimer = null;
    }
  });

  errorToast.addEventListener('focusin', () => {
    clearTimeout(toastTimer);
    toastTimer = null;
  });

  errorToast.addEventListener('focusout', () => {
    requestAnimationFrame(() => {
      if (isToastOpen() && !errorToast.contains(document.activeElement)) {
        scheduleToastAutoHide();
      }
    });
  });

  function setLiveState(state, label) {
    livePill.dataset.state = state;
    liveLabel.textContent = label;
  }

  function showAuth(message = '') {
    disconnectLive();
    hideErrorToast(false);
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

  for (const btn of statusButtons) {
    btn.addEventListener('click', () => {
      const next = btn.dataset.status;
      if (!next || next === statusFilter) return;
      statusFilter = next;
      renderStatusFilter();
      renderCards();
    });
  }

  function recomputeCounts(data) {
    let caught = 0;
    for (const card of data.cards) {
      if (card.caught) caught++;
    }
    data.caughtCount = caught;
    data.uncaughtCount = data.cards.length - caught;
  }

  function applyPendingOverlay(data) {
    if (pendingToggles.size === 0) return;
    for (const card of data.cards) {
      const pending = pendingToggles.get(card.id);
      if (pending) {
        card.caught = pending.caught;
        card.caughtAt = pending.caughtAt;
      }
    }
    recomputeCounts(data);
  }

  function getVisibleCards() {
    if (statusFilter === 'uncaught') return currentData.cards.filter((c) => !c.caught);
    if (statusFilter === 'caught') return currentData.cards.filter((c) => c.caught);
    return currentData.cards;
  }

  function findCardById(cardId) {
    return currentData.cards.find((c) => c.id === cardId) || null;
  }

  function renderSummary() {
    const totalShown = currentData.cards.length;
    const uncaught = currentData.uncaughtCount ?? currentData.cards.filter((c) => !c.caught).length;
    const caught = currentData.caughtCount ?? (totalShown - uncaught);
    summaryText.textContent = selectedDate
      ? `${selectedDate} · ${totalShown} 条 · 待抓 ${uncaught} / 已抓 ${caught}`
      : `共 ${currentData.totalCount} 条 · 待抓 ${uncaught} / 已抓 ${caught}`;
  }

  function renderStatusFilter() {
    const allCount = currentData.cards.length;
    const uncaught = currentData.uncaughtCount ?? currentData.cards.filter((c) => !c.caught).length;
    const caught = currentData.caughtCount ?? (allCount - uncaught);

    countUncaughtEl.textContent = String(uncaught);
    countAllEl.textContent = String(allCount);
    countCaughtEl.textContent = String(caught);

    for (const btn of statusButtons) {
      const isSelected = btn.dataset.status === statusFilter;
      btn.setAttribute('aria-pressed', String(isSelected));
      if (btn.dataset.status === 'uncaught') {
        btn.dataset.hasItems = String(uncaught > 0);
      }
    }
  }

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
      applyPendingOverlay(data);
      currentData = data;
      renderSummary();
      renderStatusFilter();
      renderDates(data);
      renderCards();
      if (data.serverTime) {
        updatedTime.textContent = `更新于 ${data.serverTime.slice(11)}`;
      }
      if (lightbox.open) {
        syncOpenLightbox();
      }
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

  function renderCards() {
    const visibleCards = getVisibleCards();
    if (!visibleCards.length) {
      if (!currentData.cards.length) {
        emptyTitle.textContent = '暂无特殊奇波截图';
        emptyDesc.textContent = '助手扫图发现特殊奇波后会自动实时出现在这里。';
      } else if (statusFilter === 'uncaught') {
        emptyTitle.textContent = '全部特殊奇波都已抓完';
        emptyDesc.textContent = '当前筛选下没有待抓记录，可切换到「全部」或「已抓」查看历史截图。';
      } else {
        emptyTitle.textContent = '还没有已抓记录';
        emptyDesc.textContent = '抓到奇波后点卡片右上角「标记已抓」即可勾选同步。';
      }
      emptyState.hidden = false;
      cardsList.replaceChildren();
      return;
    }

    emptyState.hidden = true;
    const latestCardId = !selectedDate && currentData.cards.length > 0 ? currentData.cards[0].id : null;
    const frag = document.createDocumentFragment();

    visibleCards.forEach((card, cardIdx) => {
      const article = document.createElement('article');
      let className = 'kibo-card';
      if (cardIdx >= 4) className += ' card-deferred';
      if (card.caught) className += ' is-caught';
      article.className = className;
      article.dataset.cardId = card.id;

      const head = document.createElement('div');
      head.className = 'card-head';

      const meta = document.createElement('div');
      meta.className = 'card-meta';

      const titleRow = document.createElement('div');
      titleRow.className = 'card-title-row';

      const h2 = document.createElement('h2');
      h2.className = 'card-name';
      h2.textContent = card.name;
      titleRow.append(h2);

      if (latestCardId && card.id === latestCardId) {
        const badge = document.createElement('span');
        badge.className = 'badge-latest';
        badge.textContent = '最新';
        titleRow.append(badge);
      }

      if (typeof card.aiConfirmed === 'boolean') {
        const aiBadge = document.createElement('span');
        aiBadge.className = card.aiConfirmed ? 'badge-ai is-ok' : 'badge-ai is-warn';
        aiBadge.textContent = card.aiConfirmed ? 'AI确认' : 'AI待核';
        if (card.aiSummary) aiBadge.title = card.aiSummary;
        titleRow.append(aiBadge);
      }

      const time = document.createElement('time');
      time.className = 'card-time';
      time.textContent = card.aiSummary ? `${card.timestamp} · ${card.aiSummary}` : card.timestamp;

      meta.append(titleRow, time);

      const catchBtn = document.createElement('button');
      catchBtn.type = 'button';
      catchBtn.className = 'catch-btn';
      catchBtn.dataset.cardId = card.id;
      const iconSpan = document.createElement('span');
      iconSpan.className = 'catch-icon';
      iconSpan.setAttribute('aria-hidden', 'true');
      const labelSpan = document.createElement('span');
      labelSpan.className = 'catch-label';
      catchBtn.append(iconSpan, labelSpan);
      applyCatchButtonState(catchBtn, card, 'card');
      catchBtn.addEventListener('click', () => toggleCardCaught(card.id, catchBtn));

      head.append(meta, catchBtn);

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
        btn.addEventListener('click', () => openLightbox(card.id, picIdx));
        grid.append(btn);
      });

      article.append(head, grid);
      frag.append(article);
    });

    cardsList.replaceChildren(frag);
  }

  function focusFallbackAfterCardRemoval(removedVisibleIdx) {
    const remainingBtns = cardsList.querySelectorAll('.catch-btn');
    if (remainingBtns.length > 0) {
      const targetIdx = Math.min(removedVisibleIdx, remainingBtns.length - 1);
      remainingBtns[targetIdx].focus();
      return;
    }
    const activeSeg = statusButtons.find((b) => b.dataset.status === statusFilter);
    activeSeg?.focus();
  }

  async function toggleCardCaught(cardId, triggerEl) {
    const card = findCardById(cardId);
    if (!card) return;

    const existingPending = pendingToggles.get(cardId);
    const confirmedCaught = existingPending ? existingPending.confirmedCaught : Boolean(card.caught);
    const confirmedCaughtAt = existingPending ? existingPending.confirmedCaughtAt : (card.caughtAt ?? null);
    const nextCaught = !Boolean(card.caught);
    const optimisticAt = nextCaught ? new Date().toISOString() : null;

    const prevVisibleIdx = getVisibleCards().findIndex((c) => c.id === cardId);
    const wasFocused = document.activeElement === triggerEl;

    const seq = (cardReqSeq.get(cardId) || 0) + 1;
    cardReqSeq.set(cardId, seq);
    pendingToggles.set(cardId, {
      caught: nextCaught,
      caughtAt: optimisticAt,
      confirmedCaught,
      confirmedCaughtAt,
      seq,
    });

    // Optimistic UI update
    card.caught = nextCaught;
    card.caughtAt = optimisticAt;
    recomputeCounts(currentData);
    renderSummary();
    renderStatusFilter();
    renderCards();
    if (lightbox.open) {
      clearLightboxError();
      syncOpenLightbox();
    } else if (wasFocused) {
      const updatedBtn = cardsList.querySelector(`.catch-btn[data-card-id="${CSS.escape(cardId)}"]`);
      if (updatedBtn) {
        updatedBtn.focus();
      } else if (prevVisibleIdx >= 0) {
        focusFallbackAfterCardRemoval(prevVisibleIdx);
      }
    }

    try {
      const resp = await fetch('/api/cards/caught', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'same-origin',
        body: JSON.stringify({ id: cardId, caught: nextCaught }),
      });

      if (cardReqSeq.get(cardId) !== seq) return;

      if (resp.status === 401) {
        pendingToggles.delete(cardId);
        showAuth('登录状态已失效，请重新输入密码。');
        return;
      }

      const body = await resp.json().catch(() => ({}));
      if (!resp.ok || !body.ok) {
        throw new Error(body.message || `保存失败 (HTTP ${resp.status})`);
      }

      pendingToggles.delete(cardId);
      const latestCard = findCardById(cardId);
      if (latestCard) {
        latestCard.caught = Boolean(body.caught);
        latestCard.caughtAt = body.caughtAt ?? null;
        recomputeCounts(currentData);
        renderSummary();
        renderStatusFilter();
        renderCards();
        if (lightbox.open) syncOpenLightbox();
      }
    } catch (err) {
      if (cardReqSeq.get(cardId) !== seq) return;
      pendingToggles.delete(cardId);

      // Rollback optimistic update on failure to last server-confirmed state
      const latestCard = findCardById(cardId);
      if (latestCard) {
        latestCard.caught = confirmedCaught;
        latestCard.caughtAt = confirmedCaughtAt;
        recomputeCounts(currentData);
        renderSummary();
        renderStatusFilter();
        renderCards();
        if (lightbox.open) syncOpenLightbox();
      }
      if (existingPending) {
        // Resync with server in case an earlier overlapped toggle succeeded
        loadCards();
      }

      const fallbackBtn = cardsList.querySelector(`.catch-btn[data-card-id="${CSS.escape(cardId)}"]`);
      const msg = err instanceof Error && err.message && !err.message.startsWith('Failed to fetch')
        ? err.message
        : '网络异常，标记状态已恢复，请重试。';
      showErrorToast(msg, lightbox.open ? lbCatchBtn : (fallbackBtn || triggerEl));
    }
  }

  function handleLiveUpdateEvent(rawData) {
    let payload = null;
    if (rawData) {
      try { payload = JSON.parse(rawData); } catch {}
    }

    if (payload && payload.reason === 'caught' && typeof payload.id === 'string') {
      if (pendingToggles.has(payload.id)) return;
      const card = findCardById(payload.id);
      if (card) {
        card.caught = Boolean(payload.caught);
        card.caughtAt = payload.caughtAt ?? null;
        recomputeCounts(currentData);
        renderSummary();
        renderStatusFilter();
        renderCards();
        if (lightbox.open) syncOpenLightbox();
        const now = new Date();
        const pad = (n) => String(n).padStart(2, '0');
        updatedTime.textContent = `更新于 ${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}`;
        return;
      }
    }

    loadCards();
  }

  function connectLive() {
    disconnectLive();
    setLiveState('connecting', '连接中');

    if ('EventSource' in window) {
      eventSource = new EventSource('/api/events', { withCredentials: true });
      eventSource.addEventListener('ready', () => setLiveState('online', '实时同步'));
      eventSource.addEventListener('update', (e) => handleLiveUpdateEvent(e.data));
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

  function openLightbox(cardId, picIdx) {
    hideErrorToast(false);
    clearLightboxError();
    lightboxNavIds = getVisibleCards().map((c) => c.id);
    if (!lightboxNavIds.includes(cardId)) {
      lightboxNavIds = currentData.cards.map((c) => c.id);
    }
    activeCardId = cardId;
    activePicIndex = picIdx;
    loadedLightboxSrc = '';
    renderLightbox(true);
    if (!lightbox.open) lightbox.showModal();
  }

  function syncOpenLightbox() {
    if (!activeCardId) return;
    lightboxNavIds = lightboxNavIds.filter((id) => Boolean(findCardById(id)));
    const card = findCardById(activeCardId);
    if (!card) {
      if (lightbox.open) lightbox.close();
      return;
    }
    renderLightbox(false);
  }

  function renderLightbox(forceImageReload) {
    const card = findCardById(activeCardId);
    if (!card) return;
    activePicIndex = Math.min(activePicIndex, Math.max(0, card.pictures.length - 1));
    const pic = card.pictures[activePicIndex] || card.pictures[0];
    if (!pic) return;

    const navIdx = lightboxNavIds.indexOf(card.id);
    lightboxTitle.textContent = `${card.name}${pic.label ? ' · ' + pic.label : ''}`;
    lightboxSubtitle.textContent = card.caught ? `${card.timestamp} · 已抓` : card.timestamp;
    lbRawLink.href = pic.rawUrl;
    lbPrev.disabled = navIdx <= 0;
    lbNext.disabled = navIdx < 0 || navIdx >= lightboxNavIds.length - 1;
    applyCatchButtonState(lbCatchBtn, card, 'lightbox');

    if (forceImageReload || loadedLightboxSrc !== pic.viewUrl) {
      resetZoom();
      loadedLightboxSrc = pic.viewUrl;
      lightboxSpinner.hidden = false;
      lightboxImg.onload = () => { lightboxSpinner.hidden = true; };
      lightboxImg.onerror = () => { lightboxSpinner.hidden = true; };
      lightboxImg.src = pic.viewUrl;
      lightboxImg.alt = lightboxTitle.textContent;
    }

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
        renderLightbox(true);
      });
      tabsFrag.append(tab);
    });
    lightboxPairTabs.replaceChildren(tabsFrag);
  }

  lightboxClose.addEventListener('click', () => lightbox.close());
  lbZoomReset.addEventListener('click', resetZoom);
  lbCatchBtn.addEventListener('click', () => {
    if (activeCardId) toggleCardCaught(activeCardId, lbCatchBtn);
  });

  lbPrev.addEventListener('click', () => {
    const navIdx = lightboxNavIds.indexOf(activeCardId);
    if (navIdx > 0) {
      clearLightboxError();
      activeCardId = lightboxNavIds[navIdx - 1];
      const nextCard = findCardById(activeCardId);
      activePicIndex = Math.min(activePicIndex, ((nextCard?.pictures.length) || 1) - 1);
      renderLightbox(true);
    }
  });

  lbNext.addEventListener('click', () => {
    const navIdx = lightboxNavIds.indexOf(activeCardId);
    if (navIdx >= 0 && navIdx < lightboxNavIds.length - 1) {
      clearLightboxError();
      activeCardId = lightboxNavIds[navIdx + 1];
      const nextCard = findCardById(activeCardId);
      activePicIndex = Math.min(activePicIndex, ((nextCard?.pictures.length) || 1) - 1);
      renderLightbox(true);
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
    clearLightboxError();
    activeCardId = null;
    lightboxNavIds = [];
    loadedLightboxSrc = '';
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
