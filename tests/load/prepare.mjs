// Writes .work/: the API settings (fresh keys each time) and the production Caddyfile with local certificates.
import { randomBytes } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';

const here = new URL('.', import.meta.url);
const work = new URL('.work/', here);
mkdirSync(work, { recursive: true });
const key = (n) => randomBytes(n).toString('base64');
const env = {
  ASPNETCORE_ENVIRONMENT: 'Production',
  Database__ConnectionString: 'Host=postgres;Database=phronesis;Username=postgres;Password=load-local;Maximum Pool Size=40;Max Auto Prepare=100;Auto Prepare Min Usages=2;No Reset On Close=true',
  Storage__RootPath: '/data/files',
  Auth__Jwt__SigningKey: key(48),
  Auth__Jwt__AccessTokenMinutes: '60',
  Mfa__SecretKey: key(32),
  Web__BaseUrl: 'https://phronesis.test',
  Cors__AllowedOrigins__0: 'https://phronesis.test',
  Network__TrustedProxies__0: '172.31.9.0/24',
  Email__FromAddress: 'noreply@phronesis.test',
  Email__SmtpHost: 'mail',
  Email__SmtpPort: '1025',
  Email__Security: 'None',
  Commerce__PaybillNumber: '400200',
  BreachedPasswords__Enabled: 'false',
  Jobs__Enabled: 'true',
  Jobs__WorkerCount: '2',
  // Every virtual visitor comes from the one k6 address, so the per-address limits are lifted here.
  // They are a separate question (security review D4).
  RateLimits__GlobalPerMinute: '1000000',
  RateLimits__AuthPerMinute: '100000',
  RateLimits__SessionPerMinute: '100000',
  RateLimits__StoreFilesPerTenMinutes: '100000',
};
writeFileSync(new URL('api.env', work), Object.entries(env).map(([k, v]) => `${k}=${v}`).join('\n') + '\n');
const caddy = readFileSync(new URL('../../deploy/caddy/Caddyfile', here), 'utf8').replace('email {$ACME_EMAIL}', 'local_certs');
writeFileSync(new URL('Caddyfile', work), caddy);
writeFileSync(new URL('admin-password', work), randomBytes(18).toString('base64url'));
console.log('prepared .work/');
