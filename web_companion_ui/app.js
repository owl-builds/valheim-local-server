(function () {
  "use strict";

  const TOKEN_KEY = "vst_companion_admin_token";

  const state = {
    activeTab: "status",
    status: null,
    mods: [],
    modsFilter: "all",
    modsSearch: "",
    backups: [],
    adminToken: sessionStorage.getItem(TOKEN_KEY) || "",
    logSource: "server",
    logPaused: false,
    logLines: [],
    lastUpdatedAt: 0,
    pendingKickTarget: "",
    lockoutTimer: null,
    lockoutLeftSec: 0,
    pollTimer: null,
    logTimer: null
  };

  const ENV_RU = {
    Clear: "Ясно",
    Twilight_Clear: "Ясные сумерки",
    Misty: "Туман",
    Darklands_dark: "Густой туман",
    Heath_clear: "Ясно (Равнины)",
    DeepForest_Mist: "Туманный лес",
    GDKing: "Туман (Древний)",
    Rain: "Дождь",
    LightRain: "Морось",
    ThunderStorm: "Шторм",
    Eikthyr: "Гроза (Эйктюр)",
    GoblinKing: "Багровое небо",
    Snow: "Снег",
    SnowStorm: "Метель",
    Ashrain: "Пепельный дождь",
    Unknown: "Нет данных"
  };

  const BACKUP_TYPE_RU = {
    auto: "Авто",
    manual: "Ручной",
    prestart: "Старт",
    prestop: "Стоп",
    prerestore: "Pre-restore",
    backup: "Архив"
  };

  function el(id) {
    return document.getElementById(id);
  }

  function fmtUptime(sec) {
    const s = Math.max(0, Math.floor(sec || 0));
    const h = Math.floor(s / 3600);
    const m = Math.floor((s % 3600) / 60);
    if (h >= 24) {
      const d = Math.floor(h / 24);
      return `${d}д ${h % 24}ч`;
    }
    return h > 0 ? `${h}ч ${m}м` : `${m}м`;
  }

  function fmtSize(bytes) {
    const b = Number(bytes || 0);
    if (b >= 1024 * 1024 * 1024) return `${(b / (1024 * 1024 * 1024)).toFixed(2)} ГБ`;
    if (b >= 1024 * 1024) return `${(b / (1024 * 1024)).toFixed(1)} МБ`;
    if (b >= 1024) return `${Math.round(b / 1024)} КБ`;
    return `${b} Б`;
  }

  function getPhaseLabel(fraction, isDay) {
    if (fraction >= 0.2 && fraction < 0.34) return "Утро";
    if (fraction >= 0.34 && fraction < 0.68) return "День";
    if (fraction >= 0.68 && fraction < 0.82) return "Закат";
    return isDay ? "День" : "Ночь";
  }

  function showToast(text, kind) {
    const stack = el("toastStack");
    const node = document.createElement("div");
    node.className = "toast" + (kind === "error" ? " is-error" : kind === "warn" ? " is-warn" : "");
    node.textContent = text;
    stack.appendChild(node);
    setTimeout(() => {
      node.remove();
    }, 3400);
  }

  async function copyText(text, triggerBtn, textEl) {
    let copied = false;
    if (navigator.clipboard && window.isSecureContext) {
      try {
        await navigator.clipboard.writeText(text);
        copied = true;
      } catch {
        copied = false;
      }
    }

    if (!copied) {
      const ta = document.createElement("textarea");
      ta.value = text;
      ta.setAttribute("readonly", "");
      ta.className = "hidden-copy-helper";
      document.body.appendChild(ta);
      ta.style.position = "fixed";
      ta.style.opacity = "0";
      ta.select();
      try {
        copied = document.execCommand("copy");
      } catch {
        copied = false;
      }
      ta.remove();
    }

    if (copied) {
      showToast(`Адрес ${text} скопирован`, "ok");
      if (triggerBtn && textEl) {
        const old = textEl.textContent;
        triggerBtn.classList.add("is-copied");
        textEl.textContent = "Скопировано";
        setTimeout(() => {
          triggerBtn.classList.remove("is-copied");
          textEl.textContent = old;
        }, 1800);
      }
    } else {
      showToast("Не удалось скопировать адрес", "error");
    }
  }

  function setTab(tab) {
    const next = tab === "admin" ? "admin" : "status";
    state.activeTab = next;
    if (window.location.hash !== `#${next}`) {
      window.history.replaceState(null, "", `#${next}`);
    }

    el("viewStatus").classList.toggle("hidden", next !== "status");
    el("viewAdmin").classList.toggle("hidden", next !== "admin");

    document.querySelectorAll("[data-tab]").forEach((btn) => {
      btn.classList.toggle("is-active", btn.dataset.tab === next);
    });

    if (next === "admin" && state.adminToken) {
      refreshLogs();
      refreshBackups();
    }
  }

  function updateAuthIndicators() {
    const loggedIn = Boolean(state.adminToken);
    el("authDotDesktop").classList.toggle("hidden", !loggedIn);
    el("authDotMobile").classList.toggle("hidden", !loggedIn);
    el("adminLoginCard").classList.toggle("hidden", loggedIn);
    el("adminDashboard").classList.toggle("hidden", !loggedIn);
  }

  async function apiFetch(url, opts) {
    const headers = Object.assign({ "Accept": "application/json" }, (opts && opts.headers) || {});
    if (state.adminToken && url.startsWith("/api/admin/") && url !== "/api/admin/login") {
      headers["Authorization"] = `Bearer ${state.adminToken}`;
    }

    const resp = await fetch(url, Object.assign({}, opts, { headers }));
    let data = null;
    try {
      data = await resp.json();
    } catch {
      data = null;
    }

    if (resp.status === 401 && url.startsWith("/api/admin/") && url !== "/api/admin/login") {
      clearSession();
    }

    return { ok: resp.ok, status: resp.status, data, headers: resp.headers };
  }

  function clearSession() {
    state.adminToken = "";
    sessionStorage.removeItem(TOKEN_KEY);
    updateAuthIndicators();
  }

  function renderStatus(s) {
    if (!s) return;
    state.status = s;
    state.lastUpdatedAt = Date.now();

    el("headerServerName").textContent = (s.server && s.server.name) || "MyValheimServer";

    const pill = el("modePill");
    pill.classList.remove("mode-live", "mode-demo", "mode-offline");
    const banner = el("modeBanner");
    const retryBtn = el("btnBannerRetry");
    banner.classList.remove("is-offline");

    if (s.mode === "live") {
      pill.classList.add("mode-live");
      el("modePillText").textContent = "LIVE";
      banner.classList.add("hidden");
    } else if (s.mode === "demo") {
      pill.classList.add("mode-demo");
      el("modePillText").textContent = "DEMO";
      banner.classList.remove("hidden");
      retryBtn.classList.add("hidden");
      el("modeBannerText").textContent = "Демо-режим: сервер сейчас выключен, показана симуляция телеметрии и реальные моды/бэкапы с диска.";
    } else {
      pill.classList.add("mode-offline");
      el("modePillText").textContent = "OFFLINE";
      banner.classList.remove("hidden");
      banner.classList.add("is-offline");
      retryBtn.classList.remove("hidden");
      el("modeBannerText").textContent = "Сервер выключен или локальный мост 127.0.0.1:24590 сейчас недоступен.";
    }

    const demoHint = el("loginDemoHint");
    demoHint.classList.toggle("hidden", s.mode !== "demo");

    const badge = el("heroStateBadge");
    badge.classList.remove("is-online", "is-demo");
    if (s.mode === "live") {
      badge.classList.add("is-online");
      badge.textContent = s.serverState === "saving" ? "СОХРАНЕНИЕ МИРА" : "СЕРВЕР ОНЛАЙН";
    } else if (s.mode === "demo") {
      badge.classList.add("is-demo");
      badge.textContent = "ДЕМО-РЕЖИМ";
    } else {
      badge.textContent = "СЕРВЕР ОФЛАЙН";
    }

    el("heroVersion").textContent = `Valheim v${(s.server && s.server.valheimVersion) || "1.0.32"}`;
    el("heroUptime").textContent = `Аптайм ${fmtUptime(s.server && s.server.uptimeSec)}`;
    el("heroWorldName").textContent = (s.server && s.server.worldName) || "MyWorld";

    const preset = (s.world && s.world.preset) || "";
    const presetChip = el("heroPresetChip");
    if (preset) {
      presetChip.textContent = `Пресет: ${preset}`;
      presetChip.classList.remove("hidden");
    } else {
      presetChip.classList.add("hidden");
    }

    const frac = Math.max(0, Math.min(1, Number((s.world && s.world.dayFraction) || 0)));
    const isDay = Boolean(s.world && s.world.isDay);
    el("heroDayText").textContent = `День ${(s.world && s.world.day) || 0}`;
    el("heroPhaseText").textContent = s.mode === "offline" ? "Офлайн" : getPhaseLabel(frac, isDay);
    el("heroGameTime").textContent = (s.world && s.world.gameTime) || "00:00";
    el("dayMarker").style.left = `${(frac * 100).toFixed(1)}%`;

    const envRaw = (s.world && s.world.environment) || "Unknown";
    el("chipWeather").textContent = `Погода: ${ENV_RU[envRaw] || envRaw}`;

    const ev = (s.world && s.world.activeEvent) || "";
    const evChip = el("chipEvent");
    evChip.classList.remove("chip-alert", "chip-muted");
    if (ev) {
      evChip.textContent = `Рейд: ${ev}`;
      evChip.classList.add("chip-alert");
    } else {
      evChip.textContent = "Рейдов нет";
      evChip.classList.add("chip-muted");
    }

    const pCount = (s.players && s.players.count) || 0;
    const pMax = (s.players && s.players.maxPlayers) || 10;
    const pChip = el("chipPlayers");
    pChip.textContent = `${pCount} / ${pMax} игроков`;
    pChip.classList.toggle("chip-emerald", pCount > 0);

    const tick = Number((s.metrics && s.metrics.tickRate) || 0);
    const tickDot = el("chipTickDot");
    tickDot.className = "dot-inline " + (tick >= 45 ? "ok" : tick >= 30 ? "warn" : tick > 0 ? "bad" : "");
    el("chipTickText").textContent = `${tick.toFixed(1)} / 50 т/с`;

    const addr = (s.network && s.network.connectAddress) || "127.0.0.1:2456";
    el("connectAddress").textContent = addr;
    el("guideAddr").textContent = addr;
    const port = (s.server && s.server.port) || 2456;
    el("connectHint").textContent = s.network && s.network.zeroTierIp
      ? `ZeroTier найден, прямой UDP ${port}, без crossplay`
      : `Локальный адрес (ZeroTier не найден), UDP ${port}`;

    const isPub = Boolean(s.server && s.server.isPublic);
    el("guideNote").textContent = isPub
      ? "Сервер открыт в списке Steam (-public 1), но надёжнее входить по прямому адресу ZeroTier."
      : "Сервер скрыт из общего списка Steam (-public 0), вход выполняется только по прямому адресу ZeroTier.";

    const tickMs = Number((s.metrics && s.metrics.tickTimeMs) || 0);
    const maxTickMs = Number((s.metrics && s.metrics.maxTickTimeMs) || 0);
    el("tickSubText").textContent = `ср. шаг ${tickMs.toFixed(1)} мс (макс ${maxTickMs.toFixed(1)} мс)`;
    const tickKpi = el("tickKpi");
    tickKpi.textContent = `${tick.toFixed(1)} т/с`;
    tickKpi.className = "chart-kpi tabular " + (tick >= 45 || tick === 0 ? "" : tick >= 30 ? "warn" : "bad");

    const ramGb = Number((s.metrics && s.metrics.ramUsedMb) || 0) / 1024;
    const ramBudgetGb = Number((s.metrics && s.metrics.ramBudgetMb) || 6144) / 1024;
    const cpuPct = Number((s.metrics && s.metrics.cpuPercent) || 0);
    el("ramKpi").textContent = `ОЗУ ${ramGb.toFixed(2)} / ${ramBudgetGb.toFixed(1)} ГБ`;
    el("cpuKpi").textContent = `ЦП ${cpuPct.toFixed(0)}%`;
    el("adminQuickStats").textContent = `${tick.toFixed(1)} т/с | ${ramGb.toFixed(2)} ГБ | ${pCount} игр.`;

    renderPlayers((s.players && s.players.list) || [], pCount, pMax);
    renderCharts(s.history || [], ramBudgetGb * 1024);

    if (s.summary) {
      el("backupsSummaryBadge").textContent = `${s.summary.backupsCount || 0} архивов`;
    }
  }

  function renderPlayers(list, count, max) {
    el("playersCountBadge").textContent = `${count} / ${max}`;
    const pubContainer = el("playersList");
    const admContainer = el("adminPlayersList");
    pubContainer.replaceChildren();
    admContainer.replaceChildren();

    if (!list.length) {
      const empty = document.createElement("div");
      empty.className = "empty-state";
      empty.textContent = "В мире сейчас тихо - игроков онлайн нет";
      pubContainer.appendChild(empty);

      const emptyAdm = empty.cloneNode(true);
      admContainer.appendChild(emptyAdm);
      return;
    }

    for (const p of list) {
      const ping = Number(p.ping || 0);
      const pingCls = ping < 70 ? "ping-ok" : ping <= 140 ? "ping-warn" : "ping-bad";
      const barsActive = ping < 70 ? 3 : ping <= 140 ? 2 : 1;

      const row = document.createElement("div");
      row.className = "player-row";

      const left = document.createElement("div");
      left.className = "player-left";
      const avatar = document.createElement("span");
      avatar.className = "player-avatar";
      avatar.textContent = (p.name || "?").slice(0, 1).toUpperCase();

      const meta = document.createElement("div");
      meta.className = "player-meta";
      const name = document.createElement("span");
      name.className = "player-name";
      name.textContent = p.name || "Unknown";
      meta.appendChild(name);

      if (p.isAdmin) {
        const adm = document.createElement("span");
        adm.className = "badge-admin";
        adm.textContent = "Админ";
        meta.appendChild(adm);
      }

      left.appendChild(avatar);
      left.appendChild(meta);

      const right = document.createElement("div");
      right.className = `ping-wrap tabular ${pingCls}`;
      const bars = document.createElement("span");
      bars.className = "signal-bars";
      for (let i = 1; i <= 3; i++) {
        const bar = document.createElement("i");
        if (i > barsActive) bar.className = "dim";
        bars.appendChild(bar);
      }
      const pText = document.createElement("span");
      pText.textContent = p.isReady === false ? "Вход..." : `${ping} мс`;
      right.appendChild(bars);
      right.appendChild(pText);

      row.appendChild(left);
      row.appendChild(right);
      pubContainer.appendChild(row);

      // Строка для админ-пульта с кнопкой кика
      const admRow = row.cloneNode(false);
      admRow.className = "player-row";
      const admLeft = left.cloneNode(true);
      const kickBtn = document.createElement("button");
      kickBtn.type = "button";
      kickBtn.className = "kick-btn";
      kickBtn.textContent = "Кик";
      kickBtn.addEventListener("click", () => openKickModal(p.name));
      admRow.appendChild(admLeft);
      admRow.appendChild(kickBtn);
      admContainer.appendChild(admRow);
    }
  }

  function renderGridLines(groupEl, width, height, steps) {
    if (groupEl.childNodes.length > 0) return;
    for (let i = 1; i < steps; i++) {
      const y = (height / steps) * i;
      const line = document.createElementNS("http://www.w3.org/2000/svg", "line");
      line.setAttribute("x1", "0");
      line.setAttribute("y1", y.toFixed(1));
      line.setAttribute("x2", String(width));
      line.setAttribute("y2", y.toFixed(1));
      line.setAttribute("class", "grid-line");
      groupEl.appendChild(line);
    }
  }

  function buildPath(points, width, height, maxY, padTop, padBottom, valueFn) {
    if (!points.length) return { line: "", area: "" };
    const usableH = height - padTop - padBottom;
    const stepX = points.length > 1 ? width / (points.length - 1) : width;

    const coords = points.map((pt, idx) => {
      const x = points.length === 1 ? width : idx * stepX;
      const v = Math.max(0, Math.min(maxY, Number(valueFn(pt) || 0)));
      const y = padTop + usableH * (1 - v / maxY);
      return [x, y];
    });

    const line = coords.map((c, i) => `${i === 0 ? "M" : "L"}${c[0].toFixed(1)},${c[1].toFixed(1)}`).join(" ");
    const baseY = (height - padBottom).toFixed(1);
    const area = `${line} L${coords[coords.length - 1][0].toFixed(1)},${baseY} L${coords[0][0].toFixed(1)},${baseY} Z`;
    return { line, area };
  }

  function renderCharts(history, ramBudgetMb) {
    const tickW = 600;
    const tickH = 120;
    const resH = 100;
    renderGridLines(el("tickGrid"), tickW, tickH, 4);
    renderGridLines(el("resGrid"), tickW, resH, 4);

    if (!history.length) {
      el("tickLine").setAttribute("d", "");
      el("tickArea").setAttribute("d", "");
      el("ramLine").setAttribute("d", "");
      el("ramArea").setAttribute("d", "");
      el("cpuLine").setAttribute("d", "");
      return;
    }

    const first = history[0];
    const mid = history[Math.floor(history.length / 2)];
    el("axisStartTick").textContent = first.label || "-60м";
    el("axisMidTick").textContent = mid.label || "-30м";
    el("axisStartRes").textContent = first.label || "-60м";
    el("axisMidRes").textContent = mid.label || "-30м";

    // Линия нормы 50 т/с при шкале 0..55
    const normY = 8 + (tickH - 14) * (1 - 50 / 55);
    el("tickTargetLine").setAttribute("y1", normY.toFixed(1));
    el("tickTargetLine").setAttribute("y2", normY.toFixed(1));

    const tickPaths = buildPath(history, tickW, tickH, 55, 8, 6, (p) => p.tickRate);
    el("tickLine").setAttribute("d", tickPaths.line);
    el("tickArea").setAttribute("d", tickPaths.area);

    const maxRamData = Math.max(ramBudgetMb, ...history.map((p) => Number(p.ramUsedMb || 0)));
    const ramMax = Math.max(2048, maxRamData * 1.08);
    const ramPaths = buildPath(history, tickW, resH, ramMax, 8, 6, (p) => p.ramUsedMb);
    const cpuPaths = buildPath(history, tickW, resH, 100, 8, 6, (p) => p.cpuPercent);

    el("ramLine").setAttribute("d", ramPaths.line);
    el("ramArea").setAttribute("d", ramPaths.area);
    el("cpuLine").setAttribute("d", cpuPaths.line);
  }

  function bindChartHover(stageId, cursorId, tooltipId, formatter) {
    const stage = el(stageId);
    const cursor = el(cursorId);
    const tooltip = el(tooltipId);

    function handleMove(clientX) {
      const history = (state.status && state.status.history) || [];
      if (!history.length) return;
      const rect = stage.getBoundingClientRect();
      const rel = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
      const idx = Math.round(rel * (history.length - 1));
      const pt = history[idx];
      const leftPx = rel * rect.width;

      cursor.style.left = `${leftPx.toFixed(1)}px`;
      cursor.classList.remove("hidden");
      tooltip.textContent = formatter(pt);
      tooltip.classList.remove("hidden");

      const tipW = tooltip.offsetWidth || 120;
      const clamped = Math.max(6, Math.min(rect.width - tipW - 6, leftPx - tipW / 2));
      tooltip.style.left = `${clamped.toFixed(1)}px`;
    }

    function hide() {
      cursor.classList.add("hidden");
      tooltip.classList.add("hidden");
    }

    stage.addEventListener("mousemove", (e) => handleMove(e.clientX));
    stage.addEventListener("mouseleave", hide);
    stage.addEventListener("touchstart", (e) => {
      if (e.touches[0]) handleMove(e.touches[0].clientX);
    }, { passive: true });
    stage.addEventListener("touchmove", (e) => {
      if (e.touches[0]) handleMove(e.touches[0].clientX);
    }, { passive: true });
    stage.addEventListener("touchend", hide);
  }

  function renderMods() {
    const q = state.modsSearch.trim().toLowerCase();
    const list = state.mods || [];

    const serverCount = list.filter((m) => m.serverAction === "Installed").length;
    const clientCount = list.filter((m) => m.serverAction === "SkippedClient").length;
    el("modsTotalBadge").textContent = String(list.length);
    el("filterAll").textContent = `Все (${list.length})`;
    el("filterServer").textContent = `Обязательные (${serverCount})`;
    el("filterClient").textContent = `Клиентские (${clientCount})`;

    const filtered = list.filter((m) => {
      if (state.modsFilter === "server" && m.serverAction !== "Installed") return false;
      if (state.modsFilter === "client" && m.serverAction !== "SkippedClient") return false;
      if (q) {
        const hay = `${m.displayName} ${m.author} ${m.packageId} ${m.source}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    const box = el("modsList");
    box.replaceChildren();

    if (!filtered.length) {
      const empty = document.createElement("div");
      empty.className = "empty-state";
      empty.textContent = list.length ? "По запросу ничего не найдено" : "Отчёт синхронизации модов отсутствует";
      box.appendChild(empty);
      return;
    }

    for (const m of filtered) {
      const row = document.createElement("div");
      row.className = "mod-row";

      const top = document.createElement("div");
      top.className = "mod-top";
      const nameWrap = document.createElement("div");
      nameWrap.className = "mod-name-wrap";

      const name = document.createElement("span");
      name.className = "mod-name";
      name.textContent = m.displayName || m.packageId;

      const ver = document.createElement("span");
      ver.className = "mod-ver";
      ver.textContent = `v${m.version || "?"}`;

      nameWrap.appendChild(name);
      nameWrap.appendChild(ver);
      top.appendChild(nameWrap);

      const cat = document.createElement("span");
      const isReq = m.serverAction === "Installed";
      cat.className = "tag " + (isReq ? "tag-req" : "");
      cat.textContent = isReq ? "Обязательный" : "Клиентский";
      top.appendChild(cat);

      const sub = document.createElement("div");
      sub.className = "mod-sub";
      const author = document.createElement("span");
      author.textContent = m.author ? `by ${m.author}` : "Unknown author";
      sub.appendChild(author);

      if (m.source) {
        const src = document.createElement("span");
        src.className = "tag";
        src.textContent = m.source;
        sub.appendChild(src);
      }

      if (m.hasWarning) {
        const warn = document.createElement("span");
        warn.className = "tag tag-warn";
        warn.textContent = "Предупреждение";
        sub.appendChild(warn);
      }

      row.appendChild(top);
      row.appendChild(sub);
      box.appendChild(row);
    }
  }

  function renderBackups(data) {
    const box = el("backupsList");
    box.replaceChildren();
    const list = (data && data.backups) || [];
    el("backupsSummaryBadge").textContent = `${list.length} архивов (${fmtSize(data && data.totalSizeBytes)})`;

    if (!list.length) {
      const empty = document.createElement("div");
      empty.className = "empty-state";
      empty.textContent = "Архивы бэкапов пока не созданы";
      box.appendChild(empty);
      return;
    }

    for (const b of list.slice(0, 8)) {
      const row = document.createElement("div");
      row.className = "backup-row";

      const left = document.createElement("div");
      left.className = "backup-left";
      const name = document.createElement("div");
      name.className = "backup-name";
      name.textContent = b.fileName;
      const date = document.createElement("div");
      date.className = "backup-date tabular";
      date.textContent = b.createdLocal || "";
      left.appendChild(name);
      left.appendChild(date);

      const right = document.createElement("div");
      right.className = "backup-right";
      const tag = document.createElement("span");
      tag.className = "tag" + (b.type === "manual" ? " tag-req" : "");
      tag.textContent = BACKUP_TYPE_RU[b.type] || b.type;
      const size = document.createElement("span");
      size.className = "backup-size tabular";
      size.textContent = fmtSize(b.sizeBytes);
      right.appendChild(tag);
      right.appendChild(size);

      row.appendChild(left);
      row.appendChild(right);
      box.appendChild(row);
    }
  }

  function renderLogs(lines) {
    const term = el("logTerminal");
    const nearBottom = term.scrollHeight - term.scrollTop - term.clientHeight < 48;
    term.replaceChildren();

    if (!lines || !lines.length) {
      const empty = document.createElement("div");
      empty.className = "log-line";
      empty.textContent = "Лог пока пуст или файл не создан.";
      term.appendChild(empty);
      return;
    }

    const frag = document.createDocumentFragment();
    for (const raw of lines) {
      const div = document.createElement("div");
      const lower = raw.toLowerCase();
      let cls = "log-line";
      if (lower.includes("error") || lower.includes("exception") || lower.includes("fail")) {
        cls += " is-err";
      } else if (lower.includes("[warning") || lower.includes("warn")) {
        cls += " is-warn";
      } else if (lower.includes("world saved") || lower.includes("opened steam server") || lower.includes("complete")) {
        cls += " is-ok";
      }
      div.className = cls;
      div.textContent = raw;
      frag.appendChild(div);
    }
    term.appendChild(frag);

    if (nearBottom) {
      term.scrollTop = term.scrollHeight;
      el("btnLogBottom").classList.add("hidden");
    } else {
      el("btnLogBottom").classList.remove("hidden");
    }
  }

  async function refreshStatus() {
    const btn = el("btnRefresh");
    btn.classList.add("is-spinning");
    try {
      const res = await apiFetch("/api/public/status");
      if (res.ok && res.data) {
        renderStatus(res.data);
      }
    } catch {
      // Тихое ожидание следующего цикла опроса
    } finally {
      setTimeout(() => btn.classList.remove("is-spinning"), 280);
    }
  }

  async function refreshMods() {
    const res = await apiFetch("/api/public/mods");
    if (res.ok && res.data) {
      state.mods = res.data.mods || [];
      renderMods();
    }
  }

  async function refreshBackups() {
    const res = await apiFetch("/api/public/backups");
    if (res.ok && res.data) {
      state.backups = res.data.backups || [];
      renderBackups(res.data);
    }
  }

  async function refreshLogs() {
    if (!state.adminToken || state.logPaused) return;
    const res = await apiFetch(`/api/admin/logs?source=${encodeURIComponent(state.logSource)}&lines=150`);
    if (res.ok && res.data) {
      state.logLines = res.data.lines || [];
      renderLogs(state.logLines);
    }
  }

  function startLockoutCountdown(seconds) {
    if (state.lockoutTimer) clearInterval(state.lockoutTimer);
    state.lockoutLeftSec = Math.max(1, seconds);
    const errBox = el("loginError");
    const input = el("pinInput");
    const btn = el("btnLoginSubmit");
    input.disabled = true;
    btn.disabled = true;

    const tick = () => {
      const mm = String(Math.floor(state.lockoutLeftSec / 60)).padStart(2, "0");
      const ss = String(state.lockoutLeftSec % 60).padStart(2, "0");
      errBox.textContent = `Слишком много попыток. Повтор через ${mm}:${ss}`;
      errBox.classList.remove("hidden");
      if (state.lockoutLeftSec <= 0) {
        clearInterval(state.lockoutTimer);
        state.lockoutTimer = null;
        input.disabled = false;
        btn.disabled = false;
        errBox.classList.add("hidden");
      }
      state.lockoutLeftSec -= 1;
    };

    tick();
    state.lockoutTimer = setInterval(tick, 1000);
  }

  async function handleLogin(e) {
    e.preventDefault();
    const input = el("pinInput");
    const errBox = el("loginError");
    const btn = el("btnLoginSubmit");
    const pin = input.value.trim();

    errBox.classList.add("hidden");
    input.classList.remove("is-error");

    if (!pin) {
      errBox.textContent = "Введите PIN-код администратора.";
      errBox.classList.remove("hidden");
      input.classList.add("is-error");
      return;
    }

    btn.disabled = true;
    try {
      const res = await apiFetch("/api/admin/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ pin })
      });

      if (res.ok && res.data && res.data.token) {
        state.adminToken = res.data.token;
        sessionStorage.setItem(TOKEN_KEY, state.adminToken);
        input.value = "";
        updateAuthIndicators();
        showToast("Вы вошли в пульт администратора", "ok");
        await Promise.all([refreshLogs(), refreshBackups()]);
        return;
      }

      if (res.status === 429 && res.data) {
        const retryAfter = Number(res.data.retryAfterSec || res.headers.get("Retry-After") || 60);
        startLockoutCountdown(retryAfter);
        return;
      }

      input.classList.add("is-error");
      errBox.textContent = (res.data && res.data.message) || "Неверный PIN.";
      errBox.classList.remove("hidden");
    } catch {
      errBox.textContent = "Ошибка соединения с сервером.";
      errBox.classList.remove("hidden");
    } finally {
      if (!state.lockoutTimer) {
        btn.disabled = false;
      }
    }
  }

  async function runAction(payload, btnToDisable) {
    if (btnToDisable) btnToDisable.disabled = true;
    try {
      const res = await apiFetch("/api/admin/action", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload)
      });

      if (!res.data) {
        showToast("Пустой ответ от сервера", "error");
        return null;
      }

      if (res.ok && res.data.ok) {
        showToast(res.data.message || "Готово", "ok");
        refreshStatus();
        refreshLogs();
        return res.data;
      }

      showToast(res.data.message || "Ошибка выполнения", "error");
      return res.data;
    } catch {
      showToast("Ошибка сети при отправке команды", "error");
      return null;
    } finally {
      if (btnToDisable) btnToDisable.disabled = false;
    }
  }

  function openKickModal(playerName) {
    state.pendingKickTarget = playerName;
    el("kickModalTitle").textContent = `Кикнуть игрока «${playerName}»?`;
    el("kickModal").classList.remove("hidden");
  }

  function closeKickModal() {
    state.pendingKickTarget = "";
    el("kickModal").classList.add("hidden");
  }

  function bindEvents() {
    document.querySelectorAll("[data-tab]").forEach((btn) => {
      btn.addEventListener("click", () => setTab(btn.dataset.tab));
    });

    el("btnRefresh").addEventListener("click", () => {
      refreshStatus();
      refreshMods();
      if (state.activeTab === "admin" && state.adminToken) {
        refreshLogs();
        refreshBackups();
      }
    });

    el("btnBannerRetry").addEventListener("click", refreshStatus);

    el("btnCopyAddress").addEventListener("click", () => {
      copyText(el("connectAddress").textContent, el("btnCopyAddress"), el("btnCopyAddressText"));
    });

    el("btnGuideCopy").addEventListener("click", () => {
      copyText(el("guideAddr").textContent, null, null);
    });

    el("modsSearch").addEventListener("input", (e) => {
      state.modsSearch = e.target.value;
      renderMods();
    });

    document.querySelectorAll("#modsFilters [data-filter]").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.modsFilter = btn.dataset.filter;
        document.querySelectorAll("#modsFilters .filter-pill").forEach((b) => {
          b.classList.toggle("is-active", b === btn);
        });
        renderMods();
      });
    });

    bindChartHover("tickChartStage", "tickCursor", "tickTooltip", (pt) => {
      return `${pt.label}  ${Number(pt.tickRate || 0).toFixed(1)} т/с`;
    });

    bindChartHover("resChartStage", "resCursor", "resTooltip", (pt) => {
      const gb = (Number(pt.ramUsedMb || 0) / 1024).toFixed(2);
      return `${pt.label}  ОЗУ ${gb} ГБ  ЦП ${Number(pt.cpuPercent || 0).toFixed(0)}%`;
    });

    el("btnPinToggle").addEventListener("click", () => {
      const input = el("pinInput");
      const show = input.type === "password";
      input.type = show ? "text" : "password";
      el("btnPinToggle").textContent = show ? "Скрыть" : "Показать";
    });

    el("loginForm").addEventListener("submit", handleLogin);

    el("btnLogout").addEventListener("click", async () => {
      await apiFetch("/api/admin/logout", { method: "POST" });
      clearSession();
      showToast("Вы вышли из пульта", "warn");
    });

    el("btnActionSave").addEventListener("click", () => {
      runAction({ action: "save" }, el("btnActionSave"));
    });

    el("btnActionGc").addEventListener("click", () => {
      runAction({ action: "gc" }, el("btnActionGc"));
    });

    el("btnReloadLists").addEventListener("click", () => {
      runAction({ action: "reload-lists" }, el("btnReloadLists"));
    });

    el("sayForm").addEventListener("submit", async (e) => {
      e.preventDefault();
      const input = el("sayInput");
      const msg = input.value.trim();
      if (!msg) return;
      const res = await runAction({ action: "say", message: msg }, el("btnSaySend"));
      if (res && res.ok) input.value = "";
    });

    document.querySelectorAll("[data-say]").forEach((btn) => {
      btn.addEventListener("click", () => {
        el("sayInput").value = btn.dataset.say;
        el("sayInput").focus();
      });
    });

    document.querySelectorAll("#cmdPresets [data-cmd]").forEach((btn) => {
      btn.addEventListener("click", () => {
        el("cmdInput").value = btn.dataset.cmd;
        el("cmdInput").focus();
      });
    });

    el("cmdForm").addEventListener("submit", async (e) => {
      e.preventDefault();
      const input = el("cmdInput");
      const cmd = input.value.trim();
      if (!cmd) return;
      const res = await runAction({ action: "command", command: cmd }, el("btnCmdSend"));
      if (res) {
        const box = el("cmdOutputBox");
        box.classList.remove("hidden");
        el("cmdOutputTitle").textContent = `> ${cmd}`;
        el("cmdOutputPre").textContent = (res.output && res.output.length)
          ? res.output.join("\n")
          : (res.message || "");
      }
    });

    el("btnClearCmdOutput").addEventListener("click", () => {
      el("cmdOutputBox").classList.add("hidden");
      el("cmdOutputPre").textContent = "";
    });

    document.querySelectorAll("[data-log]").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.logSource = btn.dataset.log;
        document.querySelectorAll("[data-log]").forEach((b) => {
          b.classList.toggle("is-active", b === btn);
        });
        state.logPaused = false;
        el("btnLogPause").classList.remove("is-paused");
        el("btnLogPause").textContent = "Пауза";
        refreshLogs();
      });
    });

    el("btnLogPause").addEventListener("click", () => {
      state.logPaused = !state.logPaused;
      const btn = el("btnLogPause");
      btn.classList.toggle("is-paused", state.logPaused);
      btn.textContent = state.logPaused ? "Продолжить" : "Пауза";
      if (!state.logPaused) refreshLogs();
    });

    el("btnLogBottom").addEventListener("click", () => {
      const term = el("logTerminal");
      term.scrollTop = term.scrollHeight;
      el("btnLogBottom").classList.add("hidden");
    });

    el("logTerminal").addEventListener("scroll", () => {
      const term = el("logTerminal");
      const nearBottom = term.scrollHeight - term.scrollTop - term.clientHeight < 48;
      el("btnLogBottom").classList.toggle("hidden", nearBottom);
    });

    el("btnKickCancel").addEventListener("click", closeKickModal);
    el("kickModal").addEventListener("click", (e) => {
      if (e.target === el("kickModal")) closeKickModal();
    });
    el("btnKickConfirm").addEventListener("click", async () => {
      const target = state.pendingKickTarget;
      closeKickModal();
      if (target) {
        await runAction({ action: "kick", target }, null);
      }
    });

    setInterval(() => {
      if (!state.lastUpdatedAt) return;
      const sec = Math.max(0, Math.round((Date.now() - state.lastUpdatedAt) / 1000));
      el("freshnessText").textContent = sec < 2 ? "Обновлено только что" : `Обновлено ${sec} с назад`;
    }, 1000);
  }

  function init() {
    bindEvents();
    updateAuthIndicators();
    const initialTab = window.location.hash === "#admin" ? "admin" : "status";
    setTab(initialTab);

    refreshStatus();
    refreshMods();
    refreshBackups();

    state.pollTimer = setInterval(refreshStatus, 3000);
    state.logTimer = setInterval(() => {
      if (state.activeTab === "admin" && state.adminToken && !state.logPaused) {
        refreshLogs();
      }
    }, 3500);
  }

  init();
})();
