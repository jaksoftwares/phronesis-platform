// Builds launch-sized data through the API, the way staff and families would: a Super Admin and a reviewer
// (both with two-step verification), published notes and past papers, store products, plans, and learners
// with finished profiles. Writes .work/data.json for k6. Run inside the load network (see README.md).
import { createHmac } from 'node:crypto';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';

const API = 'http://prod-api:8080/api/v1';
const MAIL = 'http://mail:8025/api/v1';
const WORK = '/work';
const PASSWORD = 'a load test sentence';
const LEARNERS = Number(process.env.LEARNERS ?? 1000);
const NOTES = Number(process.env.NOTES ?? 160);
const PAPERS = Number(process.env.PAPERS ?? 40);
const ADMIN = 'load-admin@phronesis.test';
const adminPassword = readFileSync(`${WORK}/admin-password`, 'utf8').trim();

async function call(method, path, { token, body, form } = {}) {
  const headers = token ? { Authorization: `Bearer ${token}` } : {};
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const r = await fetch(API + path, { method, headers, body: form ?? (body === undefined ? undefined : JSON.stringify(body)) });
  const text = await r.text();
  const data = text ? JSON.parse(text) : null;
  if (r.status >= 300 && r.status !== 202) throw new Error(`${method} ${path} → ${r.status} ${text.slice(0, 300)}`);
  return { status: r.status, data };
}

const b32 = (s) => { const a = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'; let bits = ''; for (const c of s.replace(/=+$/, '')) bits += a.indexOf(c).toString(2).padStart(5, '0'); return Buffer.from(bits.match(/.{8}/g).map((x) => parseInt(x, 2))); };
const totp = (key) => { const m = Buffer.alloc(8); m.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000))); const h = createHmac('sha1', key).update(m).digest(); const o = h[19] & 15; return String((h.readUInt32BE(o) & 0x7fffffff) % 1e6).padStart(6, '0'); };

/** Staff sign in with two-step verification, setting it up on the first sign-in (the key is kept in .work/). */
async function staffToken(email, password) {
  const signIn = await call('POST', '/auth/sign-in', { body: { email, password } });
  const challengeToken = signIn.data.challengeToken;
  const keyFile = `${WORK}/totp-${email}`;
  if (existsSync(keyFile))
    return (await call('POST', '/auth/mfa/verify', { body: { challengeToken, code: totp(b32(readFileSync(keyFile, 'utf8'))) } })).data.accessToken;
  const setup = await call('POST', '/auth/mfa/setup', { body: { challengeToken } });
  writeFileSync(keyFile, setup.data.secret);
  const done = await call('POST', '/auth/mfa/setup/confirm', { body: { challengeToken, code: totp(b32(setup.data.secret)) } });
  return done.data.accessToken;
}

async function mailTo(email, subject) {
  for (let i = 0; i < 60; i++) {
    const q = encodeURIComponent(subject ? `to:${email} subject:"${subject}"` : `to:${email}`);
    const found = await (await fetch(`${MAIL}/search?query=${q}`)).json();
    const id = found.messages?.[0]?.ID;
    if (id) return (await (await fetch(`${MAIL}/message/${id}`)).json()).HTML;
    await new Promise((r) => setTimeout(r, 1000));
  }
  throw new Error(`no "${subject}" for ${email}`);
}
const tokenIn = (html) => decodeURIComponent(/token=([^&"]+)/.exec(html)[1]);

function pdf(pages, label) {
  const objects = ['<< /Type /Catalog /Pages 2 0 R >>', '', '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>'];
  const kids = [];
  for (let i = 1; i <= pages; i++) {
    const stream = `BT /F1 18 Tf 72 720 Td (${label} page ${i}) Tj ET`;
    objects.push(`<< /Length ${stream.length} >>\nstream\n${stream}\nendstream`);
    objects.push(`<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents ${objects.length} 0 R /Resources << /Font << /F1 3 0 R >> >> >>`);
    kids.push(`${objects.length} 0 R`);
  }
  objects[1] = `<< /Type /Pages /Kids [${kids.join(' ')}] /Count ${pages} >>`;
  let body = '%PDF-1.4\n';
  const offsets = [];
  objects.forEach((o, i) => { offsets.push(Buffer.byteLength(body)); body += `${i + 1} 0 obj\n${o}\nendobj\n`; });
  const xref = Buffer.byteLength(body);
  body += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n${offsets.map((o) => `${String(o).padStart(10, '0')} 00000 n \n`).join('')}`;
  body += `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return Buffer.from(body, 'latin1');
}

async function pool(items, size, work) {
  let next = 0;
  const results = [];
  await Promise.all(Array.from({ length: size }, async () => { while (next < items.length) { const i = next++; results[i] = await work(items[i], i); } }));
  return results;
}

const WORDS = ['fractions', 'photosynthesis', 'algebra', 'grammar', 'electricity', 'ecosystems', 'kiswahili insha', 'geometry', 'cells', 'map reading', 'probability', 'forces', 'poetry', 'nutrition', 'chemical reactions', 'ratios'];

// ---- staff
const resume = existsSync(`${WORK}/content.json`) ? JSON.parse(readFileSync(`${WORK}/content.json`, 'utf8')) : null;
const admin = await staffToken(ADMIN, adminPassword);
for (const f of (await call('GET', '/admin/feature-flags', { token: admin })).data)
  await call('PUT', `/admin/feature-flags/${f.key}`, { token: admin, body: { enabled: true } });
const reviewerEmail = 'load-reviewer@phronesis.test';
if (!resume) {
await call('POST', '/admin/staff/invitations', { token: admin, body: { email: reviewerEmail, displayName: 'Load Reviewer', departmentId: null, jobTitle: null, roles: ['academic_reviewer'] } });
await call('POST', '/auth/invitation/accept', { body: { token: tokenIn(await mailTo(reviewerEmail, null)), password: PASSWORD } });
}
const reviewer = resume ? null : await staffToken(reviewerEmail, PASSWORD);
console.log('staff ready');

// ---- content: notes and past papers in the launch grades' subjects, published after review
const grades = (await call('GET', '/reference')).data.grades.filter((g) => [7, 8, 9].includes(Number(g.number)));
const offerings = grades.flatMap((g) => g.subjects.map((s) => ({ grade: Number(g.number), subject: s.code, name: s.name })));
const specs = [
  ...Array.from({ length: NOTES }, (_, i) => ({ type: 'Notes', i })),
  ...Array.from({ length: PAPERS }, (_, i) => ({ type: 'PastPaper', i })),
];
const published = resume?.published ?? await pool(specs, 4, async ({ type, i }) => {
  const o = offerings[i % offerings.length];
  const word = WORDS[i % WORDS.length];
  const title = type === 'Notes' ? `${o.name} notes: ${word} ${i + 1}` : `${o.name} Grade ${o.grade} end of term paper ${i + 1}`;
  const { data } = await call('POST', '/admin/resources', { token: admin, body: { type, title, description: `Grade ${o.grade} ${o.name}, ${word}. Worked examples and practice.` } });
  const id = data.id;
  await call('PUT', `/admin/resources/${id}/classification`, { token: admin, body: { grades: [o.grade], subjects: [o.subject], topics: null, objectives: null, tags: [word] } });
  const form = new FormData();
  form.append('file', new Blob([pdf(6, title.replace(/[()\\]/g, ''))], { type: 'application/pdf' }), 'document.pdf');
  await call('POST', `/admin/resources/${id}/file`, { token: admin, form });
  if (type === 'PastPaper')
    await call('PUT', `/admin/resources/${id}/exam`, { token: admin, body: { kind: 'EndOfTerm', year: 2026, term: 2, paperNumber: 1, durationMinutes: 150, totalMarks: 100, source: null } });
  await call('POST', `/admin/resources/${id}/submit`, { token: admin, body: { changeNote: null } });
  await call('POST', `/admin/content-review/${id}/start`, { token: reviewer });
  await call('PUT', `/admin/content-review/${id}/checks`, { token: reviewer, body: { checks: ['CurriculumFit', 'Accuracy', 'Language', 'Rights', 'Safeguarding'] } });
  await call('POST', `/admin/content-review/${id}/approve`, { token: reviewer, body: { note: null, publish: true, publishAt: null } });
  return { id, type, grade: o.grade, subject: o.subject, word };
});
console.log(`published ${published.length} resources`);

// ---- store and plans
const papers = published.filter((r) => r.type === 'PastPaper');
const products = resume?.products ?? await pool(papers, 4, async (p, i) => {
  const { data } = await call('POST', '/admin/store/products', { token: admin, body: { slug: null, title: `End of term paper ${i + 1}`, description: null, kind: 'Paper', paperIds: [p.id], price: 150, salePrice: null, saleStartsAt: null, saleEndsAt: null, previewPages: null, downloadLimit: null, linkMinutes: null, markingSchemesIncluded: null, markingSchemePrice: null } });
  await call('POST', `/admin/store/products/${data.id}/list`, { token: admin });
  return data.slug;
});
const plans = resume?.plans ?? [];
if (!resume) for (const [code, name, price] of [['learner-monthly', 'Learner monthly', 1500], ['learner-term', 'Learner term', 4000]]) {
  const { data } = await call('POST', '/admin/plans', { token: admin, body: { code, audience: 'Learner', name, description: null, price, duration: 'P30D', entitlements: [{ key: 'content.premium', quantity: null, grades: null }], sortOrder: plans.length } });
  await call('POST', `/admin/plans/${data.id}/offer`, { token: admin });
  plans.push(data.id);
}
console.log(`listed ${products.length} products, offered ${plans.length} plans`);
writeFileSync(`${WORK}/content.json`, JSON.stringify({ published, products, plans }));

// ---- the terms and privacy policy people accept when registering (published by staff before launch)
for (const kind of ['Terms', 'Privacy']) {
  const r = await fetch(`${API}/legal/${kind.toLowerCase()}`);
  if (r.status === 404)
    await call('POST', '/admin/legal-documents', { token: admin, body: { kind, title: kind === 'Terms' ? 'Terms of use' : 'Privacy policy', body: `# ${kind}\n\nLoad test text.`, changeSummary: null } });
}

// ---- learners: register, confirm from the email, finish the profile
const legal = async (kind) => (await call('GET', `/legal/${kind}`)).data.version;
const [termsVersion, privacyVersion] = [await legal('terms'), await legal('privacy')];
const emails = Array.from({ length: LEARNERS }, (_, i) => `load-learner-${i + 1}@phronesis.test`);
await pool(emails, 8, (email, i) => call('POST', '/auth/register', { body: { accountType: 'Learner', displayName: `Load Learner ${i + 1}`, email, password: PASSWORD, termsVersion, privacyVersion } }));
console.log('registered');
await pool(emails, 8, async (email, i) => {
  await call('POST', '/auth/verify-email', { body: { token: tokenIn(await mailTo(email, 'Confirm your email address')) } });
  const { data } = await call('POST', '/auth/sign-in', { body: { email, password: PASSWORD } });
  const o = offerings.filter((x) => x.grade === 7 + (i % 3));
  await call('PUT', '/me/learner-profile', { token: data.accessToken, body: { dateOfBirth: '2012-03-01', grade: 7 + (i % 3), countyCode: 1 + (i % 47), subjects: o.slice(0, 5).map((x) => x.subject) } });
});
console.log('learners ready');

writeFileSync(`${WORK}/data.json`, JSON.stringify({ password: PASSWORD, learners: emails, resources: published, products, plans, words: WORDS }, null, 1));
console.log('wrote data.json');
