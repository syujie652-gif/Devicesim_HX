'use strict';
// Standalone RCS4-like client. Use only against an isolated simulator.
// node leegiot-wire-test.js 127.0.0.1 4000 [--no-key]
const net = require('net');
const assert = require('assert');
const host = process.argv[2] || '127.0.0.1';
const port = Number(process.argv[3] || 4000);
const noKey = process.argv.includes('--no-key');
const socket = new net.Socket();
const received = [];
let frame = '', depth = 0, quoted = false, escaped = false, fault = null;
let closed = false;
socket.setEncoding('utf8');
socket.on('data', chunk => {
    for (const ch of chunk) {
        if (!depth) {
            if (ch !== '{') continue;
            frame = ch; depth = 1; quoted = escaped = false; continue;
        }
        frame += ch;
        if (frame.length > 65536) { fault = new Error('Frame too large'); socket.destroy(); return; }
        if (quoted) {
            if (escaped) escaped = false;
            else if (ch === '\\') escaped = true;
            else if (ch === '"') quoted = false;
        } else if (ch === '"') quoted = true;
        else if (ch === '{') depth++;
        else if (ch === '}' && --depth === 0) {
            try {
                const msg = JSON.parse(frame);
                received.push(msg);
                console.log('[RX]', JSON.stringify(msg));
            } catch (err) { fault = err; }
            frame = '';
        }
    }
});
socket.on('error', err => { fault = err; });
socket.on('close', () => { closed = true; });
function sleep(ms) { return new Promise(resolve => setTimeout(resolve, ms)); }
async function waitFor(name, predicate, start = 0, timeout = 5000) {
    const until = Date.now() + timeout;
    while (Date.now() < until) {
        if (fault) throw fault;
        const msg = received.slice(start).find(predicate);
        if (msg) { console.log('[PASS]', name); return msg; }
        if (closed) throw new Error('Socket closed before ' + name);
        await sleep(25);
    }
    throw new Error('Timeout: ' + name);
}
function send(code, msgid, content) {
    const msg = { code, msgid, version: '2', content };
    console.log('[TX]', JSON.stringify(msg));
    socket.write(JSON.stringify(msg));
}
function isStatus(m) { return m.code === 'status'; }
function checkV2(m) {
    assert.strictEqual(m.version, '2');
    assert.match(m.msgid, /^[A-Za-z0-9_-]{8}$/);
}
function checkStatus(m) {
    checkV2(m);
    const c = m.content;
    assert(c && c.rgb && Array.isArray(c.keys));
    for (let k = 1; k <= 6; k++) assert(c.keys.some(x => x['key' + k] === 'up' || x['key' + k] === 'down'));
    for (const k of ['kls', 'eos', 'eis']) assert(c[k] && typeof c[k] === 'object');
    for (const k of ['power', 'rssi', 'qos', 'time']) assert.strictEqual(typeof m.common[k], 'number');
}
async function commandAck(code, id, content) {
    const from = received.length;
    send(code, id, content);
    const ack = await waitFor(code + ' ACK', m => m.code === 'ack' && m.msgid === id, from);
    checkV2(ack);
}
async function main() {
    socket.connect(port, host);
    const device = await waitFor('device handshake', m => m.code === 'device');
    assert.strictEqual(received[0], device);
    checkV2(device);
    assert(device.content.SN);
    for (const k of ['FIRM_VER_H', 'FIRM_VER_L', 'FIRM_DATE', 'DEV_TYPE_H', 'DEV_TYPE_L', 'PROTOCOL_VERSION']) assert(k in device.content);
    assert.strictEqual(device.content.PROTOCOL_VERSION, 2);
    for (const [code,id] of [['heartbeat','hb000001'],['heatbeat','hb000002']]) {
        const from = received.length;
        send(code,id,{heartbeat:30});
        const status = await waitFor(code + ' immediate status', isStatus, from, 1500);
        checkStatus(status); assert.notStrictEqual(status.msgid,id);
    }
    await commandAck('light','lt000003',{rgb:{color:2,on:500,off:500},repeat:3});
    const epoch = Math.floor(Date.now()/1000);
    await commandAck('time','tm000004',{time:epoch});
    await commandAck('ioctrl','io000005',{kls:{kl1:{repeat:2,on:300,off:300}},eos:{eo1:{repeat:1,on:100,off:100}}});
    const from = received.length;
    const periodic = await waitFor('periodic status with RGB and IO', m => isStatus(m) && m.content?.rgb?.color === 2 && m.content?.kls?.kl1?.repeat === 2 && m.content?.eos?.eo1?.repeat === 1, from, 4500);
    checkStatus(periodic);
    assert(Math.abs(periodic.common.time - epoch) <= 10);
    if (!noKey) {
        console.log('请在 WPF 按钮盒中按住 K1，然后松开（30秒内）。');
        const start = received.length;
        const down = await waitFor('K1 down', m => m.code === 'key' && m.content?.keys?.some(k => k.key1 === 'down'), start, 30000);
        checkV2(down);
        const up = await waitFor('K1 up', m => m.code === 'key' && m.content?.keys?.some(k => k.key1 === 'up'), received.indexOf(down)+1, 30000);
        checkV2(up);
        for (const m of [down,up]) {
            assert.strictEqual(typeof m.common.time, 'number');
            socket.write(JSON.stringify({code:'ack',msgid:m.msgid,version:'2'}));
        }
    }
    console.log('PASS: Leegiot V2 protocol checks completed' + (noKey ? ' (key checks skipped)' : ''));
}
main().catch(err => { console.error('[FAIL]',err.message); process.exitCode = 1; }).finally(() => socket.destroy());
