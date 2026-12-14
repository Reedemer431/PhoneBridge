// Offline known-answer checks on PUBLIC fixture scalars only (variable-time arithmetic).
import assert from 'node:assert/strict';
import { createHash, createHmac, createECDH, ECDH, hkdfSync, scryptSync,
  verify, X509Certificate } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const hex = s => Buffer.from(s.replaceAll('-', ''), 'hex');
const integer = b => BigInt('0x' + b.toString('hex'));
const scalar = n => hex(n.toString(16).padStart(64, '0'));
const sha = b => createHash('sha256').update(b).digest();
const mac = (k, b) => createHmac('sha256', k).update(b).digest();
const b64 = b => b.toString('base64url');
const bytes = s => Buffer.from(s, 'base64url');
const p = 0xffffffff00000001000000000000000000000000ffffffffffffffffffffffffn;
const q = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n;
const mod = a => (a % p + p) % p;
function fields(...values) {
  return Buffer.concat(values.flatMap(value => {
    const b = Buffer.from(value);
    const length = Buffer.alloc(8);
    length.writeBigUInt64LE(BigInt(b.length));
    return [length, b];
  }));
}
function point(buf) {
  const full = ECDH.convertKey(buf, 'prime256v1', undefined, undefined, 'uncompressed');
  return [integer(full.subarray(1, 33)), integer(full.subarray(33))];
}
const M = point(hex('02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f'));
const N = point(hex('03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49'));
function inverse(a) {
  let [r, s, u, v] = [p, mod(a), 0n, 1n];
  while (s) {
    const k = r / s;
    [r, s, u, v] = [s, r % s, v, u - k * v];
  }
  assert.equal(r, 1n);
  return mod(u);
}
function add(a, b) {
  if (!a || !b) return a ?? b;
  const [x, y] = a, [z, t] = b;
  if (x === z && mod(y + t) === 0n) return null;
  const m = x === z ? (3n*x*x - 3n)*inverse(2n*y) : (t-y)*inverse(z-x);
  const rx = mod(m*m-x-z);
  return [rx, mod(m*(x-rx)-y)];
}
const neg = ([x,y]) => [x, mod(-y)];
function multiply(n, base) {
  let acc = null;
  while (n > 0n) {
    if (n & 1n) acc = add(acc, base);
    base = add(base, base);
    n >>= 1n;
  }
  return acc;
}
function generatorTimes(n) {
  const ec = createECDH('prime256v1');
  ec.setPrivateKey(scalar(n));
  return point(ec.getPublicKey());
}
const encode = ([x,y]) => Buffer.concat([Buffer.from([4]), scalar(x), scalar(y)]);
function compute({wA,wB,x,y,A,B,aad}) {
  const pa = add(generatorTimes(x), multiply(wA, M));
  const pb = add(generatorTimes(y), multiply(wB, N));
  function confirm(k, w) {
    const tt = fields(A, B, encode(pa), encode(pb), encode(k), scalar(w));
    const digest = sha(tt);
    const keys = Buffer.from(hkdfSync('sha256', digest.subarray(16), Buffer.alloc(0),
      Buffer.concat([Buffer.from('ConfirmationKeys'), aad]), 32));
    return {digest: digest.toString('hex'), a: b64(mac(keys.subarray(0,16),tt)),
      b: b64(mac(keys.subarray(16),tt))};
  }
  const phone = confirm(multiply(x,add(pb,neg(multiply(wA,N)))), wA);
  const pc = confirm(multiply(y,add(pa,neg(multiply(wB,M)))), wB);
  return {pA:b64(encode(pa)),pB:b64(encode(pb)),phone,pc};
}
export function manualValues(input, androidPin, pcPin) {
  const {sessionId,txId,nonce,phoneCode,pcCode,xHex,yHex} = input;
  const derive = code => integer(scryptSync(code,fields('PhoneBridge/SPAKE2/w/1',
    hex(sessionId)),32,{N:16384,r:8,p:1})) % q;
  const A = fields('Android',hex(androidPin)), B = fields('Windows',hex(pcPin));
  return compute({wA:derive(phoneCode), wB:derive(pcCode), x:integer(hex(xHex)),
    y:integer(hex(yHex)), A,B,aad:fields('PhoneBridge/SPAKE2/1',hex(sessionId),
      hex(txId),bytes(nonce),A,B)});
}
function checkPublishedVector() {
  // RFC 9382 Appendix B, A="server", B="client", empty AAD.
  const w = 0x2ee57912099d31560b3a44b1184b9b4866e904c49d12ac5042c97dca461b1a5fn;
  const out = compute({wA:w,wB:w,A:'server',B:'client',aad:Buffer.alloc(0),
    x:0x43dd0fd7215bdcb482879fca3220c6a968e66d70b1356cac18bb26c84a78d729n,
    y:0xdcb60106f276b02606d8ef0a328c02e4b629f84f89786af5befb0bc75b6e66ben});
  assert.deepEqual(out.pc,out.phone);
  assert.equal(out.pc.digest,'0e0672dc86f8e45565d338b0540abe6915bdf72e2b35b5c9e5663168e960a91b');
  assert.equal(bytes(out.pc.a).toString('hex'),'58ad4aa88e0b60d5061eb6b5dd93e80d9c4f00d127c65b3b35b1b5281fee38f0');
  assert.equal(bytes(out.pc.b).toString('hex'),'d3e2e547f1ae04f2dbdbf0fc4b79f8ecff2dff314b5d32fe9fcef2fb26dc459b');
}
function checkScenario(scenario, frames) {
  const old = scenario.initial?.oldActive ?? null;
  let android = old, windows = old, decision = null, staged = false, confirmed = false;
  let failures = 0, session, txn, binding, expiry, clock = scenario.now;
  for (const step of scenario.steps) {
    if (step.now !== undefined) clock = step.now;
    if (step.event) {
      if (step.event === 'prepare-lease-expires-before-ready') {
        assert.equal(decision,'PREPARED');
        decision = 'ABORTED';
      } else {
        assert.ok(staged);
        assert.equal(android,step.androidActive);
        assert.equal(windows,step.windowsActive);
        assert.equal(confirmed,step.newBusinessAllowed);
      }
      continue;
    }
    const f = frames[step.frame];
    assert.equal(f.v,1,step.frame);
    if (f.type === 'PAIR_OPEN') txn = f.txId;
    assert.equal(f.txId,txn,step.frame);
    if (f.type === 'PAIR_CHALLENGE') {
      if (session) assert.equal(session,f.sessionId);
      session = f.sessionId;
      expiry = f.expiresAt;
    }
    if (f.sessionId) assert.equal(f.sessionId,session);
    if (f.bindingId) {
      binding ??= f.bindingId;
      assert.equal(f.bindingId,binding);
    }
    switch (f.type) {
      case 'PAIR_PREPARE':
        assert.ok(clock === undefined || clock < expiry || decision === 'PREPARED');
        assert.ok(decision === null || decision === 'PREPARED');
        decision = 'PREPARED';
        staged = true;
        break;
      case 'PAIR_READY':
        assert.ok(staged && decision === 'PREPARED');
        if (!step.drop) {
          decision = 'COMMITTED';
          windows = binding;
        }
        break;
      case 'PAIR_COMMIT':
        assert.ok(staged && decision === 'COMMITTED');
        if (!step.drop) android = binding;
        break;
      case 'PAIR_COMMITTED':
        assert.equal(android,binding);
        assert.equal(windows,binding);
        confirmed = true;
        break;
      case 'PAIR_STATUS':
        assert.ok(staged);
        break;
      case 'PAIR_STATE':
        assert.equal(f.state,decision);
        if (f.state === 'ABORTED') staged = false;
        break;
      case 'PAIR_ERROR':
        if (f.code === 'PAIR_WINDOW_EXPIRED') assert.ok(clock >= expiry);
        else {
          failures++;
          assert.equal(f.remainingManualAttempts,5-failures);
          assert.equal(f.code,failures === 5 ? 'PAIRING_ATTEMPTS_EXCEEDED':'INVALID_PAIRING_CODE');
        }
        break;
    }
  }
  const expected = scenario.expect.activeOnBoth ?? scenario.expect.oldActive;
  assert.equal(android,expected);
  assert.equal(windows,expected);
  if (scenario.expect.remaining !== undefined) assert.equal(5-failures,scenario.expect.remaining);
  if (scenario.expect.prepared === false) assert.equal(decision,null);
  if (scenario.expect.oldEpochAccepted === false) assert.ok(confirmed && android !== old);
  if (scenario.expect.newBusinessAllowed === false) assert.equal(confirmed,false);
}
function check() {
  checkPublishedVector();
  const v = JSON.parse(readFileSync(new URL('./pairing-vectors.json',import.meta.url)));
  const m=v.frames, qr=JSON.parse(bytes(v.qr.text.slice('phonebridge:pair:v1:'.length)));
  assert.ok(v.qr.text.startsWith('phonebridge:pair:v1:'));
  assert.deepEqual(qr,v.qr.payload);
  const uri = p => 'phonebridge:pair:v1:' + b64(Buffer.from(JSON.stringify(p)));
  assert.equal(uri(qr), v.qr.text);
  for (const {payload,uriBytes,fitsEncoder} of v.m4Qr) {
    const encoded = uri(payload);
    assert.equal(Buffer.byteLength(encoded), uriBytes);
    assert.equal(uriBytes <= 666, fitsEncoder);
    assert.deepEqual(JSON.parse(bytes(encoded.slice('phonebridge:pair:v1:'.length))),payload);
    for (const k of ['v','sessionId','pcPin','credential','expiresAt']) assert.equal(payload[k], qr[k]);
    if (!fitsEncoder) {
      const compact = {...payload, lanCandidates:[...payload.lanCandidates]};
      delete compact.bluetoothName;
      while (compact.lanCandidates.length > 1 && uri(compact).length > 666) compact.lanCandidates.pop();
      assert.ok(compact.lanCandidates.length > 0 && uri(compact).length <= 666);
      assert.equal(compact.lanCandidates[0],payload.lanCandidates[0]);
    }
  }
  for (const frame of Object.values(m)) assert.ok(Buffer.byteLength(JSON.stringify(frame)) <= 8192);
  for (const [role,cert] of Object.entries(v.tls)) {
    const key = new X509Certificate(bytes(cert.cert)).publicKey;
    assert.equal(sha(key.export({format:'der',type:'spki'})).toString('hex'),cert.pin,role);
  }
  assert.equal(qr.pcPin,v.tls.windows.pin);
  assert.equal(qr.credential,m.qrProof.credential);
  assert.equal(qr.sessionId,m.qrChallenge.sessionId);
  assert.equal(qr.expiresAt,m.qrChallenge.expiresAt);
  assert.equal(m.qrProof.clientCert,v.tls.android.cert);
  const proofInput = fields('PhoneBridge/QR-Proof/1',hex(qr.sessionId),hex(m.qrProof.txId),
    bytes(m.qrChallenge.nonce),hex(v.tls.android.pin),hex(qr.pcPin),sha(bytes(qr.credential)));
  const key = new X509Certificate(bytes(m.qrProof.clientCert)).publicKey;
  assert.ok(verify('sha256',proofInput,key,bytes(m.qrProof.signature)));
  assert.ok(!verify('sha256',Buffer.concat([proofInput,Buffer.from([0])]),key,bytes(m.qrProof.signature)));
  for (const attempt of v.manualAttempts) {
    const {prefix,input}=attempt, out=manualValues(input,v.tls.android.pin,v.tls.windows.pin);
    assert.equal(m[prefix+'A'].point,out.pA);
    assert.equal(m[prefix+'B'].point,out.pB);
    assert.equal(m[prefix+'Ca'].mac,out.phone.a);
    assert.equal(m[prefix+'Challenge'].nonce,input.nonce);
    if (input.phoneCode===input.pcCode) {
      assert.deepEqual(out.phone,out.pc);
      assert.equal(out.pc.b,m[prefix+'Cb'].mac);
      assert.equal(out.pc.digest,attempt.ttSha256);
    } else {
      assert.notEqual(out.phone.a,out.pc.a);
      assert.equal(m[prefix+'Error'].code,attempt.remaining ? 'INVALID_PAIRING_CODE':'PAIRING_ATTEMPTS_EXCEEDED');
      assert.equal(m[prefix+'Error'].remainingManualAttempts,attempt.remaining);
    }
  }
  for(const scenario of v.scenarios) {
    for(const step of scenario.steps) if(step.frame) assert.ok(m[step.frame],step.frame);
    checkScenario(scenario,m);
  }
  for (const [name,expected] of Object.entries(v.frameHex)) {
    const json = Buffer.from(JSON.stringify(m[name]));
    const prefix = Buffer.alloc(5);
    prefix.writeUInt32BE(1+json.length);
    prefix[4] = 1;
    assert.equal(Buffer.concat([prefix,json]).toString('hex'),expected);
  }
  const replay=v.scenarios.find(s=>s.name==='lost-commit-and-restart');
  const delivered=replay.steps.filter(s=>s.frame && !s.drop).map(s=>m[s.frame].type);
  assert.deepEqual(delivered.slice(-4),['PAIR_STATUS','PAIR_STATE','PAIR_COMMIT','PAIR_COMMITTED']);
  console.log('OK: RFC 9382 KAT, two pins, M4 QR sizes and RFCOMM frame budget, QR signature, mutual confirmations, five wrong codes, framing and '+v.scenarios.length+' scenario traces');
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) check();
