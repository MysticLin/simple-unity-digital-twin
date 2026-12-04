// 虚拟设备.js —— 在电脑上模拟真机的 WebSocket 服务（零依赖，Node 18+）
//
// 用途：手边没有设备时，用它验证 Unity 客户端 / 打包后的 exe 是否工作正常。
// 协议与固件 caiyu_web_server.cc 一致：hello / telemetry / snapshot / ping / action / drive ...
//
// 用法：
//   node 虚拟设备.js                 # 默认监听 80 端口
//   node 虚拟设备.js 8080            # 换端口（80 需要管理员权限）
//
// 然后在 Unity 里把 IP 填 127.0.0.1（端口对上）、关掉离线模拟，点「连接」。
//
// 它会做四件事：
//   1. 握手后接受订阅，按约 20 Hz 推姿态帧（系统定时器粒度约 15.6 ms，实测 18~22 Hz）
//   2. 收到 ping 原样回 pong（用于测时延）
//   3. 收到 action / drive / emotion / lamp 就更新状态并打日志
//   4. 自动演示：站着 → 坐下 → 挥手 → 走 → 停，循环，方便看姿态解算

const http = require('http');
const crypto = require('crypto');

const PORT = parseInt(process.argv[2] || '80', 10);
const WS_GUID = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11';

// ---------------------------------------------------------------- 设备状态
const state = {
  state: 'idle',
  voice: false,
  emotion: 'neutral',
  action: 'stand',
  busy: false,
  drive: 'none',
  speed: 100,
  legs: [90, 90, 90, 90],   // LF RF LB RB，逻辑角
  trims: [0, 0, 0, 0],
  lamp: { on: true, mode: 2, brightness: 60, speed: 100, r: 255, g: 107, b: 53 },
};

// ---------------------------------------------------------------- 动作表
// 简化版：只描述站立 / 坐下 / 挥手三种的腿角，够看姿态解算
const POSES = {
  stand: [90, 90, 90, 90],
  sit: [90, 90, 20, 20],
  prone: [20, 20, 20, 20],
  wave: [90, 40, 90, 90],
};

let subscribers = new Set();   // 已订阅的 socket

// ---------------------------------------------------------------- 帧编码 / 解码
function encodeFrame(text) {
  const payload = Buffer.from(text, 'utf8');
  const len = payload.length;
  let header;
  if (len < 126) {
    header = Buffer.from([0x81, len]);
  } else if (len < 65536) {
    header = Buffer.alloc(4);
    header[0] = 0x81; header[1] = 126; header.writeUInt16BE(len, 2);
  } else {
    header = Buffer.alloc(10);
    header[0] = 0x81; header[1] = 127;
    header.writeBigUInt64BE(BigInt(len), 2);
  }
  return Buffer.concat([header, payload]);
}

function decodeFrames(buf) {
  const out = [];
  let off = 0;
  while (off + 2 <= buf.length) {
    const b0 = buf[off], b1 = buf[off + 1];
    const opcode = b0 & 0x0f;
    const masked = (b1 & 0x80) !== 0;
    let len = b1 & 0x7f;
    let p = off + 2;
    if (len === 126) { len = buf.readUInt16BE(p); p += 2; }
    else if (len === 127) { len = Number(buf.readBigUInt64BE(p)); p += 8; }
    const maskKey = masked ? buf.slice(p, p + 4) : null;
    if (masked) p += 4;
    if (p + len > buf.length) break;
    const payload = Buffer.from(buf.slice(p, p + len));
    if (masked) for (let i = 0; i < len; i++) payload[i] ^= maskKey[i % 4];
    out.push({ opcode, payload });
    off = p + len;
  }
  return { frames: out, rest: buf.slice(off) };
}

// ---------------------------------------------------------------- 报文
function telemetryJson() {
  // 设备时间：用进程启动以来的毫秒数，模拟 esp_timer
  return JSON.stringify({
    type: 'telemetry',
    t: Math.floor(process.uptime() * 1000),
    state: state.state,
    voice: state.voice,
    emotion: state.emotion,
    action: state.action,
    busy: state.busy,
    drive: state.drive,
    speed: state.speed,
    legs: state.legs,
    trims: state.trims,
    lamp: state.lamp,
  });
}

function broadcast(json) {
  const frame = encodeFrame(json);
  for (const s of subscribers) {
    try { s.write(frame); } catch { subscribers.delete(s); }
  }
}

// ---------------------------------------------------------------- 自动演示
let demoPhase = 0;
const DEMO = [
  { action: 'stand', legs: POSES.stand, drive: 'none', ms: 3000 },
  { action: 'sit', legs: POSES.sit, drive: 'none', ms: 3000 },
  { action: 'wave', legs: POSES.wave, drive: 'none', ms: 2500 },
  { action: 'stand', legs: POSES.stand, drive: 'none', ms: 1500 },
  { action: 'walk', legs: POSES.stand, drive: 'forward', ms: 3000 },
  { action: 'stand', legs: POSES.stand, drive: 'none', ms: 2000 },
];

function nextDemo() {
  const d = DEMO[demoPhase % DEMO.length];
  demoPhase++;
  state.action = d.action;
  state.drive = d.drive;
  state.legs = d.legs.slice();
  setTimeout(nextDemo, d.ms);
}
nextDemo();

// 行走时让腿来回摆，看起来像在走
let walkPhase = 0;
setInterval(() => {
  if (state.drive === 'forward') {
    walkPhase += 0.35;
    const a = Math.round(90 + 28 * Math.sin(walkPhase));
    const b = Math.round(90 - 28 * Math.sin(walkPhase));
    state.legs = [a, b, a, b];
  }
}, 100);

// 20 Hz 推送（自校正：setInterval 在 Windows 上会漂到 ~62ms）
let nextTick = Date.now();
function pushTick() {
  if (subscribers.size > 0) broadcast(telemetryJson());
  nextTick += 50;
  // 落后太多（例如系统卡顿）就重置基准，避免补发风暴
  if (Date.now() - nextTick > 200) nextTick = Date.now();
  setTimeout(pushTick, Math.max(0, nextTick - Date.now()));
}
pushTick();

// ---------------------------------------------------------------- HTTP / WS
const server = http.createServer((req, res) => {
  res.writeHead(200, { 'Content-Type': 'text/plain; charset=utf-8' });
  res.end('虚拟设备运行中。WebSocket 地址：ws://127.0.0.1:' + PORT + '/ws\n');
});

server.on('upgrade', (req, socket) => {
  const key = req.headers['sec-websocket-key'];
  if (!key) { socket.destroy(); return; }
  const accept = crypto.createHash('sha1').update(key + WS_GUID).digest('base64');
  socket.write(
    'HTTP/1.1 101 Switching Protocols\r\n' +
    'Upgrade: websocket\r\n' +
    'Connection: Upgrade\r\n' +
    'Sec-WebSocket-Accept: ' + accept + '\r\n\r\n'
  );
  socket.setNoDelay(true);
  console.log('[连接] 客户端接入，路径', req.url);

  let buffer = Buffer.alloc(0);
  socket.on('data', (chunk) => {
    buffer = Buffer.concat([buffer, chunk]);
    const { frames, rest } = decodeFrames(buffer);
    buffer = rest;
    for (const f of frames) {
      if (f.opcode === 0x8) { subscribers.delete(socket); socket.end(); return; }
      if (f.opcode !== 0x1) continue;
      handleMessage(socket, f.payload.toString('utf8'));
    }
  });

  socket.on('close', () => { subscribers.delete(socket); console.log('[断开] 客户端离开'); });
  socket.on('error', () => { subscribers.delete(socket); });
});

function handleMessage(socket, text) {
  let msg;
  try { msg = JSON.parse(text); } catch { return; }
  const type = msg.type;

  if (type === 'ping') {
    socket.write(encodeFrame(JSON.stringify({ type: 'pong', t: msg.t })));
    return;
  }
  if (type === 'hello') {
    socket.write(encodeFrame(JSON.stringify({
      type: 'hello', telemetry: true, device: 'virtual-dog',
    })));
    return;
  }
  if (type === 'telemetry') {
    if (msg.enable === false) {
      subscribers.delete(socket);
      console.log('[退订]');
      return;
    }
    subscribers.add(socket);
    console.log('[订阅] 频率', msg.hz || 20, 'Hz；当前订阅者', subscribers.size);
    socket.write(encodeFrame(telemetryJson()));   // 立即给一帧
    return;
  }
  if (type === 'snapshot') {
    socket.write(encodeFrame(telemetryJson()));
    return;
  }
  if (type === 'action') {
    state.action = msg.action;
    state.legs = (POSES[msg.action] || POSES.stand).slice();
    state.busy = true;
    setTimeout(() => { state.busy = false; }, 800);
    state.drive = 'none';
    console.log('[动作]', msg.action);
    return;
  }
  if (type === 'drive') {
    state.drive = msg.direction || 'none';
    console.log('[行进]', state.drive);
    return;
  }
  if (type === 'emotion') {
    state.emotion = msg.emotion || 'neutral';
    console.log('[表情]', state.emotion);
    return;
  }
  if (type === 'lamp') {
    Object.assign(state.lamp, {
      on: msg.on !== undefined ? msg.on : state.lamp.on,
      mode: msg.mode !== undefined ? msg.mode : state.lamp.mode,
      brightness: msg.brightness !== undefined ? msg.brightness : state.lamp.brightness,
      speed: msg.speed !== undefined ? msg.speed : state.lamp.speed,
      r: msg.r !== undefined ? msg.r : state.lamp.r,
      g: msg.g !== undefined ? msg.g : state.lamp.g,
      b: msg.b !== undefined ? msg.b : state.lamp.b,
    });
    console.log('[灯带]', JSON.stringify(state.lamp));
    return;
  }
  if (type === 'speed') {
    state.speed = msg.value || state.speed;
    console.log('[调速]', state.speed);
    return;
  }
  console.log('[其他]', type);
}

server.listen(PORT, () => {
  console.log('虚拟设备已启动');
  console.log('  WebSocket: ws://127.0.0.1:' + PORT + '/ws');
  console.log('  Unity 里填 IP 127.0.0.1，关掉「离线模拟」，点「连接」');
  console.log('  自动演示中：站 → 坐 → 挥手 → 走 → 停');
});
