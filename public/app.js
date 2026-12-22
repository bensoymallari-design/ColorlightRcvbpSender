const state = {
  via: "player",
  fileId: null,
  summary: null,
  card: null,
  cards: [],
  action: 0,
};

const logEl = document.getElementById("log");
const cardsEl = document.getElementById("cards");

function log(message) {
  const stamp = new Date().toLocaleTimeString();
  logEl.textContent = `${stamp}  ${message}`;
}

function setBusy(busy) {
  document.body.style.cursor = busy ? "progress" : "";
  document.querySelectorAll("button").forEach((button) => {
    if (busy) button.dataset.wasDisabled = button.disabled ? "1" : "0";
    button.disabled = busy ? true : button.dataset.wasDisabled === "1";
  });
  if (!busy) updateActions();
}

function beginAction(message) {
  state.action += 1;
  log(message);
  setBusy(true);
  return state.action;
}

function finishAction(id, message) {
  if (id !== state.action) return;
  setBusy(false);
  if (message) log(message);
}

async function api(path, options) {
  const res = await fetch(path, options);
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || `Request failed (${res.status})`);
  return data;
}

function metric(label, value) {
  return `<div class="metric"><span>${label}</span><strong>${value}</strong></div>`;
}

function renderSummary(summary) {
  const box = document.getElementById("fileSummary");
  const main = summary.main;
  const metrics = main
    ? [
        metric("Module", `${main.moduleWidth} × ${main.moduleHeightStored}`),
        metric("Scan", `1/${main.scan}`),
        metric("Control area", `${main.maxWidth} × ${main.maxHeight}`),
        metric("Chip id", main.chipIdHex),
        metric("Gray", `${main.grayLevel}-bit`),
        metric("Gamma", Number(main.gamma).toFixed(2)),
        metric("Line direction", main.lineDirLabel),
        metric("Data groups", main.thirtyTwoGroup ? "32-group flag set" : "32-group flag clear"),
      ].join("")
    : metric("Main record", "Missing");

  const warns = summary.warnings.length
    ? `<ul class="warns">${summary.warnings.map((w) => `<li>${escapeHtml(w)}</li>`).join("")}</ul>`
    : `<p class="hint">File checks passed for a 5A-75E.</p>`;

  const rows = summary.records
    .map(
      (r) =>
        `<tr><td>${r.id}</td><td>${escapeHtml(r.name)}</td><td>${r.bytes}</td><td>${r.empty ? "Empty" : "Present"}</td></tr>`,
    )
    .join("");

  box.classList.remove("hidden");
  box.innerHTML = `
    <p><strong>${escapeHtml(summary.filename)}</strong> · ${summary.variant.toUpperCase()} · ${summary.bytes} bytes · version ${summary.version}${
      summary.crcOk === false ? " · checksum mismatch" : summary.crcOk ? " · checksum ok" : ""
    }</p>
    <div class="summary">${metrics}</div>
    ${warns}
    <div class="records-wrap"><table class="records"><thead><tr><th>Record</th><th>Contents</th><th>Bytes</th><th>State</th></tr></thead><tbody>${rows}</tbody></table></div>
  `;
  updateActions();
}

function escapeHtml(value) {
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function renderCards() {
  cardsEl.innerHTML = "";
  if (!state.cards.length) {
    cardsEl.innerHTML = `<p class="hint">No receiving card selected yet.</p>`;
    return;
  }
  for (const card of state.cards) {
    const el = document.createElement("button");
    el.type = "button";
    el.className = "card" + (state.card === card ? " selected" : "");
    const title = card.typeVersion || card.label || card.family || "Receiving card";
    const detail = [
      card.firmware ? `firmware ${card.firmware}` : "",
      card.senderIndex !== undefined ? `sender ${card.senderIndex}` : "",
      card.portIndex !== undefined ? `port ${card.portIndex}` : "",
      card.receiverIndex !== undefined ? `card ${card.receiverIndex}` : "",
      card.index !== undefined ? `card ${card.index}` : "",
      card.width ? `${card.width}×${card.height}` : "",
      card.controlArea ? `${card.controlArea.width}×${card.controlArea.height}` : "",
    ]
      .filter(Boolean)
      .join(" · ");
    el.innerHTML = `<span><strong>${escapeHtml(title)}</strong><small>${escapeHtml(detail)}</small></span>
      <span class="badge ${card.looksLike5A75E ? "" : "warn"}">${card.looksLike5A75E ? "5A-75E" : "Check model"}</span>`;
    el.addEventListener("click", () => {
      state.card = card;
      renderCards();
      updateActions();
      document.getElementById("targetLine").textContent = `Selected ${title}.`;
    });
    cardsEl.appendChild(el);
  }
}

function updateActions() {
  const ready = Boolean(state.fileId && state.card && state.via !== "direct");
  document.getElementById("sendBtn").disabled = !ready;
  document.getElementById("saveBtn").disabled = !ready;
  document.getElementById("readBtn").disabled = !(state.card && state.via !== "direct");
}

async function inspectFile(file) {
  const action = beginAction(`Opening ${file.name}…`);
  try {
    const buf = await file.arrayBuffer();
    const data = await api(`/api/inspect?name=${encodeURIComponent(file.name)}`, {
      method: "POST",
      headers: { "Content-Type": "application/octet-stream" },
      body: buf,
    });
    if (action !== state.action) return;
    state.fileId = data.id;
    state.summary = data.summary;
    renderSummary(data.summary);
    finishAction(action, `Opened ${data.summary.filename}.`);
  } catch (err) {
    finishAction(action, err.message);
  }
}

function playerBody() {
  return {
    host: document.getElementById("playerHost").value.trim(),
    port: document.getElementById("playerPort").value.trim(),
    user: document.getElementById("playerUser").value.trim(),
    password: document.getElementById("playerPassword").value,
  };
}

function cltBody() {
  return {
    host: document.getElementById("cltHost").value.trim(),
    port: document.getElementById("cltPort").value.trim(),
  };
}

document.querySelectorAll(".tab").forEach((tab) => {
  tab.addEventListener("click", () => {
    state.via = tab.dataset.via;
    state.card = null;
    state.cards = [];
    document.querySelectorAll(".tab").forEach((t) => t.classList.toggle("active", t === tab));
    document.querySelectorAll(".via").forEach((panel) => {
      panel.classList.toggle("hidden", panel.dataset.panel !== state.via);
    });
    renderCards();
    updateActions();
    document.getElementById("targetLine").textContent = "Detect a receiving card, then choose it here.";
  });
});

const drop = document.getElementById("drop");
drop.addEventListener("dragover", (event) => event.preventDefault());
drop.addEventListener("drop", (event) => {
  event.preventDefault();
  const file = event.dataTransfer.files[0];
  if (file) inspectFile(file);
});
document.getElementById("fileInput").addEventListener("change", (event) => {
  const file = event.target.files[0];
  if (file) inspectFile(file);
});

document.getElementById("sampleBtn").addEventListener("click", async () => {
  const res = await fetch("/api/sample");
  const blob = await res.blob();
  await inspectFile(new File([blob], "sample-5a-75e.rcvbp"));
});

document.getElementById("playerDetect").addEventListener("click", async () => {
  const host = document.getElementById("playerHost").value.trim();
  const action = beginAction(`Looking for receiving cards on player ${host}…`);
  try {
    const data = await api("/api/player/detect", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(playerBody()),
    });
    if (action !== state.action) return;
    state.cards = data.cards;
    state.card = data.cards[0] || null;
    renderCards();
    finishAction(
      action,
      data.cards.length ? `Player found ${data.cards.length} receiving card(s).` : "Player answered, and no receiving card was listed.",
    );
  } catch (err) {
    finishAction(action, err.message);
  }
});

document.getElementById("cltDetect").addEventListener("click", async () => {
  const action = beginAction("Asking CLTPlatform for senders and receiving cards…");
  try {
    const data = await api("/api/clt/detect", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(cltBody()),
    });
    if (action !== state.action) return;
    state.cards = data.cards;
    state.card = data.cards[0] || null;
    renderCards();
    finishAction(
      action,
      data.cards.length ? `CLTPlatform found ${data.cards.length} receiving card(s).` : "CLTPlatform found no receiving card.",
    );
  } catch (err) {
    finishAction(action, err.message);
  }
});

document.getElementById("directDetect").addEventListener("click", async () => {
  const iface = document.getElementById("iface").value;
  const action = beginAction(`Listening for a receiving card on ${iface}…`);
  try {
    const data = await api("/api/discover", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ iface }),
    });
    if (action !== state.action) return;
    state.cards = (data.cards || []).map((card) => ({
      ...card,
      label: `${card.family} receiving card`,
      receiverIndex: card.index,
    }));
    state.card = state.cards[0] || null;
    renderCards();
    finishAction(
      action,
      state.cards.length ? `Found ${state.cards.length} card(s) on the cable.` : "No Colorlight card answered on that interface.",
    );
  } catch (err) {
    finishAction(action, err.message);
  }
});

async function transfer(save) {
  if (!state.card || !state.fileId) return;
  if (state.card.looksLike5A75E === false) {
    const ok = confirm("The detected card did not report itself as a 5A-75E. Send this file anyway?");
    if (!ok) return;
  }
  const payload = {
    via: state.via,
    fileId: state.fileId,
    save,
    confirm: document.getElementById("saveConfirm").value.trim(),
    senderIndex: state.card.senderIndex ?? 0,
    portIndex: state.card.portIndex ?? 0,
    receiverIndex: state.card.receiverIndex ?? 0,
    ...(state.via === "player" ? playerBody() : cltBody()),
  };
  const action = beginAction(save ? "Saving parameters to the receiver…" : "Sending parameters to the card…");
  try {
    const data = await api("/api/send", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    });
    finishAction(action, data.message);
  } catch (err) {
    finishAction(action, err.message);
  }
}

document.getElementById("sendBtn").addEventListener("click", () => transfer(false));
document.getElementById("saveBtn").addEventListener("click", () => {
  document.getElementById("saveConfirmWrap").classList.remove("hidden");
  if (document.getElementById("saveConfirm").value.trim() !== "SAVE") {
    log("Type SAVE, then press Save to receiver again.");
    return;
  }
  transfer(true);
});

document.getElementById("readBtn").addEventListener("click", async () => {
  if (!state.card) return;
  const action = beginAction("Reading the parameter file back from the card…");
  try {
    const data = await api("/api/readback", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        via: state.via,
        senderIndex: state.card.senderIndex ?? 0,
        portIndex: state.card.portIndex ?? 0,
        receiverIndex: state.card.receiverIndex ?? 0,
        ...(state.via === "player" ? playerBody() : cltBody()),
      }),
    });
    if (action !== state.action) return;
    state.fileId = data.id;
    state.summary = data.summary;
    renderSummary(data.summary);
    finishAction(action, "Read the parameter file back from the card.");
  } catch (err) {
    finishAction(action, err.message);
  }
});

async function boot() {
  try {
    const status = await api("/api/status");
    const pill = document.getElementById("statusPill");
    pill.textContent = status.clt.reachable ? "CLTPlatform is running" : "CLTPlatform is not running";
    const select = document.getElementById("iface");
    select.innerHTML = status.interfaces.map((name) => `<option>${escapeHtml(name)}</option>`).join("");
  } catch (err) {
    document.getElementById("statusPill").textContent = "Local sender is not responding";
    log(err.message);
  }
  renderCards();
}

boot();
