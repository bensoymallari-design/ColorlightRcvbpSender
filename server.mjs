import http from "node:http";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import { inspectRcvbp } from "./lib/rcvbp.mjs";

const ROOT = path.dirname(fileURLToPath(import.meta.url));
const PUBLIC = path.join(ROOT, "public");
const HOST = "127.0.0.1";
const PORT = Number(process.env.PORT || 8787);
const MAX_FILE = 2 * 1024 * 1024;

const files = new Map();
let nextId = 1;

const MIME = {
  ".html": "text/html; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".svg": "image/svg+xml",
  ".rcvbp": "application/octet-stream",
};

function send(res, status, body, headers = {}) {
  const payload = Buffer.isBuffer(body) ? body : Buffer.from(body);
  res.writeHead(status, {
    "Content-Length": payload.length,
    "Cache-Control": "no-store",
    ...headers,
  });
  res.end(payload);
}

function sendJson(res, status, obj) {
  send(res, status, JSON.stringify(obj), { "Content-Type": "application/json; charset=utf-8" });
}

function readBody(req, limit) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    req.on("data", (chunk) => {
      size += chunk.length;
      if (size > limit) {
        reject(new Error("Request is too large."));
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on("end", () => resolve(Buffer.concat(chunks)));
    req.on("error", reject);
  });
}

function safeName(name) {
  const base = path.basename(String(name || "parameters.rcvbp")).replace(/[^\w.\- ()]/g, "_");
  return base.slice(0, 120) || "parameters.rcvbp";
}

function isPrivateHost(host) {
  if (host === "localhost" || host === "127.0.0.1") return true;
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(host);
  if (!m) return false;
  const p = m.slice(1).map(Number);
  if (p.some((n) => n > 255)) return false;
  const [a, b] = p;
  if (a === 10 || a === 127) return true;
  if (a === 192 && b === 168) return true;
  if (a === 172 && b >= 16 && b <= 31) return true;
  if (a === 169 && b === 254) return true;
  return false;
}

function parseTarget(host, port, fallbackPort) {
  const cleanHost = String(host || "").trim();
  const cleanPort = Number(port || fallbackPort);
  if (!isPrivateHost(cleanHost)) {
    throw new Error("Use a local address such as 127.0.0.1 or the player IP on your LAN.");
  }
  if (!Number.isInteger(cleanPort) || cleanPort < 1 || cleanPort > 65535) {
    throw new Error("Port must be between 1 and 65535.");
  }
  return { host: cleanHost, port: cleanPort };
}

async function fetchJson(url, options = {}, timeoutMs = 8000) {
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), timeoutMs);
  const target = new URL(url);
  try {
    const res = await fetch(url, { ...options, signal: ctrl.signal });
    const buf = Buffer.from(await res.arrayBuffer());
    const text = buf.toString("utf8");
    let json = null;
    try {
      json = text ? JSON.parse(text) : null;
    } catch {
      json = null;
    }
    return { status: res.status, json, text, buf, headers: res.headers };
  } catch (err) {
    if (err?.name === "AbortError") {
      throw new Error(`${target.host} did not answer within ${Math.round(timeoutMs / 1000)} seconds.`);
    }
    const code = err?.cause?.code || err?.code || "";
    if (code === "ECONNREFUSED") {
      throw new Error(`Nothing is listening at ${target.host}.`);
    }
    throw new Error(`Could not reach ${target.host}. Check the cable, the address, and that the device is powered.`);
  } finally {
    clearTimeout(timer);
  }
}

function authHeader(user, password) {
  if (!password && !user) return {};
  const token = Buffer.from(`${user || "admin"}:${password || ""}`).toString("base64");
  return { Authorization: `Basic ${token}` };
}

function cltOk(result) {
  return result.json && Number(result.json.code) === 20000;
}

async function cltPost(target, command, data, timeoutMs = 12000) {
  const result = await fetchJson(
    `http://${target.host}:${target.port}/${command}`,
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ command, data }),
    },
    timeoutMs,
  );
  if (!result.json) {
    throw new Error(`CLTPlatform on ${target.host}:${target.port} did not return JSON.`);
  }
  if (!cltOk(result)) {
    const message = result.json.message || `CLTPlatform code ${result.json.code}`;
    throw new Error(message);
  }
  return result.json;
}

function listInterfaces() {
  return Object.keys(os.networkInterfaces()).filter((name) => name !== "lo");
}

function runDiscover(iface) {
  return new Promise((resolve) => {
    const script = path.join(ROOT, "lib", "discover.py");
    const child = spawn("sudo", ["-n", "python3", script, "--iface", iface], {
      stdio: ["ignore", "pipe", "pipe"],
    });
    let out = "";
    let err = "";
    child.stdout.on("data", (d) => {
      out += d;
    });
    child.stderr.on("data", (d) => {
      err += d;
    });
    child.on("close", (code) => {
      try {
        const parsed = JSON.parse(out.trim() || "{}");
        resolve(parsed.ok === undefined ? { ok: false, error: err || `Discovery exited ${code}` } : parsed);
      } catch {
        resolve({
          ok: false,
          error: err.trim() || out.trim() || "Discovery did not return a result. Raw Ethernet needs sudo.",
        });
      }
    });
  });
}

function normalizePlayerCards(json) {
  const cards = [];
  const pushPort = (portNumber, list) => {
    for (const card of list || []) {
      const oneBased = Number(card.cltIndex || 0);
      cards.push({
        portIndex: Number(portNumber),
        receiverIndex: Math.max(0, oneBased - 1),
        label: card.productType || "Receiving card",
        firmware: card.productCode || "",
        temperature: card.temperature,
        voltage: card.voltage,
        runTime: card.runTime,
        looksLike5A75E: /5A-?75E/i.test(String(card.productType || "")),
      });
    }
  };
  if (Array.isArray(json?.netWorkPort)) {
    for (const port of json.netWorkPort) pushPort(port.portNumber ?? 0, port.receiveCard);
  } else if (Array.isArray(json?.receiveCard)) {
    pushPort(json.portNumber ?? 0, json.receiveCard);
  }
  return cards;
}

function remember(filename, buf, summary) {
  const id = String(nextId++);
  files.set(id, { filename, buf, summary });
  if (files.size > 12) {
    const oldest = files.keys().next().value;
    files.delete(oldest);
  }
  return id;
}

function requireFile(id) {
  const item = files.get(String(id || ""));
  if (!item) throw new Error("Open the parameter file again before sending.");
  return item;
}

async function handleApi(req, res, url) {
  if (req.method === "GET" && url.pathname === "/api/status") {
    let clt = { reachable: false };
    try {
      const result = await fetchJson("http://127.0.0.1:8086", {}, 1200);
      clt = {
        reachable: result.status > 0,
        message: result.json?.message || result.text.slice(0, 80),
      };
    } catch {
      clt = { reachable: false };
    }
    sendJson(res, 200, {
      clt,
      interfaces: listInterfaces(),
      platform: process.platform,
    });
    return;
  }

  if (req.method === "GET" && url.pathname === "/api/sample") {
    const sample = path.join(ROOT, "fixtures", "sample-5a-75e.rcvbp");
    const buf = fs.readFileSync(sample);
    send(res, 200, buf, {
      "Content-Type": "application/octet-stream",
      "Content-Disposition": 'attachment; filename="sample-5a-75e.rcvbp"',
    });
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/inspect") {
    const buf = await readBody(req, MAX_FILE);
    const filename = safeName(url.searchParams.get("name"));
    const summary = inspectRcvbp(buf, filename);
    const id = remember(filename, buf, summary);
    sendJson(res, 200, { id, summary });
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/discover") {
    const body = JSON.parse((await readBody(req, 4096)).toString("utf8") || "{}");
    const iface = String(body.iface || "");
    if (!listInterfaces().includes(iface)) {
      sendJson(res, 400, { error: "Choose a network interface on this computer." });
      return;
    }
    const result = await runDiscover(iface);
    sendJson(res, result.ok ? 200 : 500, result);
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/clt/detect") {
    const body = JSON.parse((await readBody(req, 4096)).toString("utf8") || "{}");
    const target = parseTarget(body.host || "127.0.0.1", body.port, 8086);
    const devices = await cltPost(target, "processor/searchAllDevice", {});
    const sets = devices.data?.deviceSet || [];
    const current = sets.find((set) => set.bCurrentDeviceSet) || sets[0];
    if (current?.ipAddress && current.bNetConnected && !current.bCurrentDeviceSet) {
      await cltPost(target, "processor/changeDeviceSet", { ipAddress: current.ipAddress });
    }
    const detected = await cltPost(target, "receiver/detectAllDevice", {}, 20000);
    const list = detected.data?.deviceList || [];
    const cards = [];
    for (const card of list) {
      let info = null;
      try {
        const detail = await cltPost(target, "receiver/getInformation", {
          senderIndex: card.senderIndex,
          portIndex: card.portIndex,
          receiverIndex: card.receiverIndex,
        });
        info = detail.data || null;
      } catch {
        info = null;
      }
      const typeVersion = info?.typeVersion || card.typeVersion || "";
      cards.push({
        senderIndex: card.senderIndex,
        portIndex: card.portIndex,
        receiverIndex: card.receiverIndex,
        typeVersion,
        controlArea: info?.controlArea || null,
        hub: info?.bubType || "",
        looksLike5A75E: /5A-?75E/i.test(typeVersion),
      });
    }
    sendJson(res, 200, {
      senders: sets,
      cards,
    });
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/player/detect") {
    const body = JSON.parse((await readBody(req, 4096)).toString("utf8") || "{}");
    const target = parseTarget(body.host, body.port, 80);
    const headers = authHeader(body.user || "admin", body.password || "");
    const result = await fetchJson(
      `http://${target.host}:${target.port}/api/smart_read_serial_info?portIndex=256&intent=scanReceiverCard`,
      { headers },
      8000,
    );
    if (result.status === 401) {
      throw new Error("The player rejected the login. Check the password for this firmware.");
    }
    if (result.status >= 400 || !result.json) {
      throw new Error(`The player at ${target.host} did not return receiver cards.`);
    }
    sendJson(res, 200, { cards: normalizePlayerCards(result.json) });
    return;
  }

  if (req.method === "POST" && url.pathname === "/api/send") {
    const body = JSON.parse((await readBody(req, 8192)).toString("utf8") || "{}");
    const file = requireFile(body.fileId);
    if (file.summary.warnings.some((w) => /zero|damaged|too small|signature/i.test(w)) && body.save) {
      throw new Error("Fix the parameter file before saving it to the receiver.");
    }
    const save = Boolean(body.save);
    if (save && body.confirm !== "SAVE") {
      throw new Error("Type SAVE to confirm writing the parameters into flash.");
    }

    if (body.via === "clt") {
      const target = parseTarget(body.host || "127.0.0.1", body.port, 8086);
      const dir = fs.mkdtempSync(path.join(os.tmpdir(), "rcvbp-"));
      const filePath = path.join(dir, file.filename.endsWith(".rcvbp") || file.filename.endsWith(".rcvp") ? file.filename : `${file.filename}.rcvbp`);
      fs.writeFileSync(filePath, file.buf);
      try {
        await cltPost(
          target,
          "receiver/saveBasicParamFromFile",
          {
            senderIndex: Number(body.senderIndex),
            portIndex: Number(body.portIndex),
            receiverIndex: Number(body.receiverIndex),
            bSave: save,
            filePathName: filePath,
          },
          30000,
        );
      } finally {
        fs.rmSync(dir, { recursive: true, force: true });
      }
      sendJson(res, 200, {
        ok: true,
        saved: save,
        via: "clt",
        message: save
          ? "Parameters were saved to the receiver flash."
          : "Parameters were sent to the receiver. They stay until the card loses power.",
      });
      return;
    }

    if (body.via === "player") {
      const target = parseTarget(body.host, body.port, 80);
      const headers = {
        ...authHeader(body.user || "admin", body.password || ""),
        "Content-Type": "application/octet-stream",
      };
      const query = new URLSearchParams({
        type: "file",
        portIndex: String(Number(body.portIndex)),
        receiverIndex: String(Number(body.receiverIndex)),
        isSend: save ? "false" : "true",
      });
      const result = await fetchJson(
        `http://${target.host}:${target.port}/api/set_rcv_params?${query}`,
        { method: "POST", headers, body: file.buf },
        30000,
      );
      if (result.status === 401) {
        throw new Error("The player rejected the login. Check the password for this firmware.");
      }
      const code = result.json?.errorCode;
      const apiCode = result.json?.apiErrorCode;
      if (result.status >= 400 || (code !== undefined && Number(code) !== 0) || (apiCode !== undefined && Number(apiCode) !== 0)) {
        throw new Error(result.json ? `Player error ${code ?? result.status}` : `Player HTTP ${result.status}`);
      }
      sendJson(res, 200, {
        ok: true,
        saved: save,
        via: "player",
        message: save
          ? "The player saved the parameters to the receiver."
          : "The player sent the parameters to the receiver.",
      });
      return;
    }

    throw new Error("Choose CLTPlatform or a Colorlight player before sending.");
  }

  if (req.method === "POST" && url.pathname === "/api/readback") {
    const body = JSON.parse((await readBody(req, 8192)).toString("utf8") || "{}");
    let buf;
    let filename = "readback.rcvbp";
    if (body.via === "clt") {
      const target = parseTarget(body.host || "127.0.0.1", body.port, 8086);
      const dir = fs.mkdtempSync(path.join(os.tmpdir(), "rcvbp-"));
      const filePath = path.join(dir, filename);
      try {
        await cltPost(
          target,
          "receiver/readBasicParamToFile",
          {
            senderIndex: Number(body.senderIndex),
            portIndex: Number(body.portIndex),
            receiverIndex: Number(body.receiverIndex),
            filePathName: filePath,
          },
          30000,
        );
        buf = fs.readFileSync(filePath);
      } finally {
        fs.rmSync(dir, { recursive: true, force: true });
      }
    } else if (body.via === "player") {
      const target = parseTarget(body.host, body.port, 80);
      const headers = authHeader(body.user || "admin", body.password || "");
      const query = new URLSearchParams({
        portIndex: String(Number(body.portIndex || 0)),
        receiverIndex: String(Number(body.receiverIndex || 0)),
        returnType: "file",
      });
      const result = await fetchJson(
        `http://${target.host}:${target.port}/api/rcv_params_file?${query}`,
        { headers },
        30000,
      );
      if (result.status === 401) throw new Error("The player rejected the login.");
      if (result.status >= 400 || result.buf.length < 36) {
        throw new Error("The player did not return a parameter file.");
      }
      buf = result.buf;
    } else {
      throw new Error("Choose CLTPlatform or a Colorlight player before reading back.");
    }
    const summary = inspectRcvbp(buf, filename);
    const id = remember(filename, buf, summary);
    sendJson(res, 200, { id, summary });
    return;
  }

  sendJson(res, 404, { error: "Unknown request." });
}

const server = http.createServer(async (req, res) => {
  try {
    const url = new URL(req.url || "/", `http://${HOST}:${PORT}`);
    if (url.pathname.startsWith("/api/")) {
      await handleApi(req, res, url);
      return;
    }
    let rel = url.pathname === "/" ? "/index.html" : url.pathname;
    rel = path.normalize(rel).replace(/^(\.\.[/\\])+/, "");
    const file = path.join(PUBLIC, rel);
    if (!file.startsWith(PUBLIC) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) {
      send(res, 404, "Not found", { "Content-Type": "text/plain; charset=utf-8" });
      return;
    }
    const ext = path.extname(file);
    send(res, 200, fs.readFileSync(file), { "Content-Type": MIME[ext] || "application/octet-stream" });
  } catch (err) {
    const message = err.message || "Request failed.";
    sendJson(res, 400, { error: message });
  }
});

server.listen(PORT, HOST, () => {
  console.log(`5A-75E parameter sender: http://${HOST}:${PORT}`);
});
