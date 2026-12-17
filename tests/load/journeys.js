// k6: what people do on Phronesis, mixed as expected at launch. Every visitor waits between steps like a person.
//   PEAK   people online at once at the target (default 900: 3 × an assumed launch peak of 300)
//   HOLD   how long to stay at the peak (default 5m)
// Pass marks (thresholds) follow the targets in README.md.
import http from 'k6/http';
import { check, group, sleep } from 'k6';
import { SharedArray } from 'k6/data';
import exec from 'k6/execution';
import crypto from 'k6/crypto';

const data = JSON.parse(open('/work/data.json'));
const learners = new SharedArray('learners', () => data.learners);
const ADMIN = 'load-admin@phronesis.test';
const adminPassword = open('/work/admin-password').trim();
const adminKey = open(`/work/totp-${ADMIN}`).trim();
const WEB = 'https://phronesis.test';
const API = 'https://api.phronesis.test/api/v1';
const PEAK = Number(__ENV.PEAK || 900);
const HOLD = __ENV.HOLD || '5m';
const stages = (share) => [
  { duration: __ENV.RAMP || '3m', target: Math.round(PEAK * share) },
  { duration: HOLD, target: Math.round(PEAK * share) },
  { duration: '1m', target: 0 },
];

export const options = {
  insecureSkipTLSVerify: true,
  discardResponseBodies: false,
  scenarios: {
    visitors: { executor: 'ramping-vus', exec: 'visitor', stages: stages(0.35), gracefulRampDown: '30s' },
    learners: { executor: 'ramping-vus', exec: 'learner', stages: stages(0.5), gracefulRampDown: '30s' },
    buyers: { executor: 'ramping-vus', exec: 'buyer', stages: stages(0.1), gracefulRampDown: '30s' },
    staff: { executor: 'ramping-vus', exec: 'staff', stages: stages(0.05), gracefulRampDown: '30s' },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    'http_req_duration{kind:page}': ['p(95)<1500'],
    'http_req_duration{kind:read}': ['p(95)<500'],
    'http_req_duration{kind:write}': ['p(95)<1000'],
    'http_req_duration{kind:signin}': ['p(95)<1500'],
    checks: ['rate>0.99'],
  },
};

/** RFC 6238 code from a base32 key. */
function totp(key) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const c of key.replace(/=+$/, '')) bits += alphabet.indexOf(c).toString(2).padStart(5, '0');
  const secret = new Uint8Array(bits.match(/.{8}/g).map((b) => parseInt(b, 2))).buffer;
  const counter = new Uint8Array(8);
  let step = Math.floor(Date.now() / 30000);
  for (let i = 7; i >= 0; i--) { counter[i] = step & 255; step = Math.floor(step / 256); }
  const h = new Uint8Array(crypto.hmac('sha1', secret, counter.buffer, 'binary'));
  const o = h[19] & 15;
  return String((((h[o] & 127) << 24) | (h[o + 1] << 16) | (h[o + 2] << 8) | h[o + 3]) % 1e6).padStart(6, '0');
}

/** Staff sign in once, with their password and a two-step code; the session lasts the whole run. */
export function setup() {
  const signIn = http.post(`${API}/auth/sign-in`, JSON.stringify({ email: ADMIN, password: adminPassword }), { headers: { 'Content-Type': 'application/json' } });
  const verified = http.post(`${API}/auth/mfa/verify`, JSON.stringify({ challengeToken: signIn.json('challengeToken'), code: totp(adminKey) }), { headers: { 'Content-Type': 'application/json' } });
  if (verified.status !== 200) throw new Error(`staff sign-in failed: ${verified.status} ${verified.body}`);
  return { staffToken: verified.json('accessToken') };
}

const pick = (list) => list[Math.floor(Math.random() * list.length)];
const think = (min, max) => sleep(min + Math.random() * (max - min));
const json = { 'Content-Type': 'application/json' };
/** The payment report is a form with an optional receipt picture; sent here without one. */
function multipart(fields) {
  const boundary = `----k6${Math.random().toString(16).slice(2)}`;
  const body = Object.entries(fields).map(([k, v]) => `--${boundary}\r\nContent-Disposition: form-data; name="${k}"\r\n\r\n${v}\r\n`).join('') + `--${boundary}--\r\n`;
  return { body, type: `multipart/form-data; boundary=${boundary}` };
}
const page = (path, name) => http.get(WEB + path, { tags: { kind: 'page', name } });

/** Someone looking around the public site: home, the exam papers, a paper, subjects, prices. */
export function visitor() {
  const ok = (r) => check(r, { 'page answers 200': (x) => x.status === 200 });
  ok(page('/', 'home'));
  think(3, 8);
  ok(page(`/exams?grade=${7 + Math.floor(Math.random() * 3)}`, 'exams'));
  think(3, 8);
  ok(page(`/exams/${pick(data.products)}`, 'exam paper'));
  think(3, 8);
  ok(page('/subjects', 'subjects'));
  think(3, 8);
  ok(page('/pricing', 'pricing'));
  think(5, 15);
}

const session = {};
function signedIn() {
  if (!session.token) {
    const email = learners[(exec.vu.idInTest - 1) % learners.length];
    const r = http.post(`${API}/auth/sign-in`, JSON.stringify({ email, password: data.password }), { headers: json, tags: { kind: 'signin', name: 'sign in' } });
    check(r, { 'signed in': (x) => x.status === 200 });
    session.token = r.json('accessToken');
  }
  return { Authorization: `Bearer ${session.token}` };
}
const read = (path, name, auth) => http.get(API + path, { headers: auth, tags: { kind: 'read', name } });

/** A learner studying: home, assigned work, the library, a search, a resource and its document. */
export function learner() {
  const auth = signedIn();
  const ok = (r, what) => check(r, { [what]: (x) => x.status === 200 });
  group('home', () => {
    ok(read('/auth/me', 'me', auth), 'me');
    ok(read('/me/learning', 'learning home', auth), 'learning home');
    ok(read('/me/learning/assigned-work', 'assigned work', auth), 'assigned work');
    ok(read('/me/class-bookings', 'class bookings', auth), 'class bookings');
  });
  think(5, 15);
  ok(read('/library/lists/Recent?limit=12', 'library recent', auth), 'library recent');
  think(3, 10);
  const search = read(`/library/search?q=${encodeURIComponent(pick(data.words))}&size=20`, 'library search', auth);
  ok(search, 'library search');
  think(3, 10);
  const resource = pick(data.resources);
  ok(read(`/library/resources/${resource.id}`, 'resource', auth), 'resource');
  const activity = http.post(`${API}/me/learning/resources/${resource.id}/activity`, JSON.stringify({ kind: 'Opened', seconds: null }), { headers: { ...auth, ...json }, tags: { kind: 'write', name: 'activity' } });
  check(activity, { 'activity recorded': (x) => x.status < 300 });
  if (Math.random() < 0.3) {
    // Opening the document: a short-lived link, then the watermarked file.
    const link = read(`/library/resources/${resource.id}/file-link`, 'file link', auth);
    if (link.status === 200 && link.json('url')) {
      const file = http.get('https://api.phronesis.test' + link.json('url').replace(/^https?:\/\/[^/]+/, ''), { tags: { kind: 'file', name: 'document' } });
      check(file, { 'document opens': (x) => x.status === 200 });
    }
  }
  think(10, 30);
  ok(read('/me/learning/progress', 'progress', auth), 'progress');
  think(10, 30);
}

/** A family paying for a plan: places an order and reports the M-PESA payment. */
export function buyer() {
  const auth = signedIn();
  ok(read('/plans?audience=Learner', 'plans', auth));
  think(5, 15);
  const order = http.post(`${API}/me/orders`, JSON.stringify({ planId: pick(data.plans), forLearnerId: null }), { headers: { ...auth, ...json }, tags: { kind: 'write', name: 'place order' } });
  check(order, { 'order placed': (x) => x.status === 200 || x.status === 201 });
  think(20, 60);
  if (order.status < 300) {
    const code = 'T' + Array.from({ length: 9 }, () => 'ABCDEFGHJKLMNPQRSTUVWXYZ0123456789'[Math.floor(Math.random() * 34)]).join('');
    const form = multipart({ code, amount: String(order.json('total')), phone: '0711000888', paidAt: new Date().toISOString() });
    const pay = http.post(`${API}/me/orders/${order.json('id')}/payments`, form.body, { headers: { ...auth, 'Content-Type': form.type }, tags: { kind: 'write', name: 'report payment' } });
    check(pay, { 'payment reported': (x) => x.status < 300 });
  }
  think(30, 90);
  function ok(r) { check(r, { plans: (x) => x.status === 200 }); }
}

/** Staff working through the day: orders, the payments queue, the dashboard. */
export function staff(setupData) {
  const auth = { Authorization: `Bearer ${setupData.staffToken}` };
  const ok = (r, what) => check(r, { [what]: (x) => x.status === 200 });
  ok(read('/admin/payments?status=Submitted&page=1&size=20', 'payments queue', auth), 'payments queue');
  think(10, 30);
  ok(read('/admin/orders?page=1&size=20', 'orders', auth), 'orders');
  think(10, 30);
  ok(read('/reports/dashboard', 'dashboard', auth), 'dashboard');
  think(20, 60);
}
