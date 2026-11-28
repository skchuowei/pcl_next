'use strict';

/**
 * pcl-next 账号与同步 API —— Node.js 原型（非生产）
 *
 * 目的：在正式 ASP.NET Core + PostgreSQL 服务端落地前，用 deployment 插件提供一个
 * 可公网访问的最小 API，供客户端联调《docs/协议/账号与同步协议.md》的注册/登录/同步流程。
 *
 * 明确限制：
 *  - 全部数据存内存，进程重启/重新部署即丢失；
 *  - 不发送验证邮件、不实现 TOTP；
 *  - 禁止输入真实密码、真实微软刷新令牌或任何真实凭证；
 *  - 仅用于协议联调，不可作为生产服务。
 */

const http = require('node:http');
const crypto = require('node:crypto');

const PORT = Number(process.env.PORT || 8000);
const MAX_BODY = 64 * 1024;
const MAX_ITEMS = 500;
const MAX_ITEM_BYTES = 64 * 1024;
const MAX_TOTAL_BYTES = 2 * 1024 * 1024;

const usersByEmail = new Map();
const usersById = new Map();
const devices = new Map();          // userId -> Map(deviceId -> device)
const accessTokens = new Map();     // tokenHash -> { userId, deviceId, expiresAt }
const refreshTokens = new Map();    // tokenHash -> { userId, deviceId, expiresAt }
const vaults = new Map();           // userId -> { schemeVersion, passwordWrap, recoveryWrap }
const items = new Map();            // userId -> Map(itemId -> item)
const cursors = new Map();          // userId -> last seq
const rateBuckets = new Map();      // ip|bucket -> { count, reset }

function nowIso() {
    return new Date().toISOString();
}

function randomId() {
    return crypto.randomBytes(16).toString('hex');
}

function sha256(text) {
    return crypto.createHash('sha256').update(text, 'utf8').digest('hex');
}

function json(res, status, body, extraHeaders = {}) {
    const payload = JSON.stringify(body);
    res.writeHead(status, {
        'Content-Type': 'application/json; charset=utf-8',
        'Cache-Control': 'no-store',
        'Access-Control-Allow-Origin': '*',
        'Access-Control-Allow-Headers': 'Authorization, Content-Type, If-Match',
        'Access-Control-Allow-Methods': 'GET, POST, PUT, DELETE, OPTIONS',
        'Access-Control-Expose-Headers': 'RateLimit-Limit, RateLimit-Remaining, RateLimit-Reset, Retry-After',
        ...extraHeaders
    });
    res.end(payload);
}

function fail(res, status, code, message) {
    json(res, status, { code, message, requestId: randomId() });
}

function readJson(req) {
    return new Promise((resolve, reject) => {
        let size = 0;
        let tooLarge = false;
        const chunks = [];
        req.on('data', chunk => {
            size += chunk.length;
            if (size > MAX_BODY) tooLarge = true;
            else chunks.push(chunk);
        });
        req.on('end', () => {
            if (tooLarge) return reject(Object.assign(new Error('too_large'), { code: 'too_large' }));
            if (chunks.length === 0) return resolve({});
            try {
                resolve(JSON.parse(Buffer.concat(chunks).toString('utf8')));
            } catch {
                reject(Object.assign(new Error('bad_json'), { code: 'bad_json' }));
            }
        });
        req.on('error', reject);
    });
}

function hitRateLimit(ip, bucket, limit, windowMs) {
    const key = `${ip}|${bucket}`;
    const now = Date.now();
    let entry = rateBuckets.get(key);
    if (!entry || entry.reset <= now) {
        entry = { count: 0, reset: now + windowMs };
        rateBuckets.set(key, entry);
    }
    entry.count += 1;
    return {
        allowed: entry.count <= limit,
        limit,
        remaining: Math.max(0, limit - entry.count),
        resetSeconds: Math.ceil(entry.reset / 1000)
    };
}

function rateHeaders(result) {
    return {
        'RateLimit-Limit': String(result.limit),
        'RateLimit-Remaining': String(result.remaining),
        'RateLimit-Reset': String(result.resetSeconds)
    };
}

function authenticate(req) {
    const header = req.headers['authorization'] || '';
    const match = /^Bearer\s+(.+)$/i.exec(header);
    if (!match) return null;
    const session = accessTokens.get(sha256(match[1]));
    if (!session) return null;
    if (session.expiresAt <= Date.now()) {
        accessTokens.delete(sha256(match[1]));
        return null;
    }
    const user = usersById.get(session.userId);
    if (!user) return null;
    const device = devices.get(user.id)?.get(session.deviceId);
    if (!device || device.revokedAt) return null;
    device.lastSeenAt = nowIso();
    return { user, device };
}

function passwordHash(password, saltHex) {
    return crypto.scryptSync(password, Buffer.from(saltHex, 'hex'), 64).toString('hex');
}

function safeEqualHex(a, b) {
    const left = Buffer.from(a, 'hex');
    const right = Buffer.from(b, 'hex');
    return left.length === right.length && crypto.timingSafeEqual(left, right);
}

function issueTokens(user, device) {
    const accessToken = crypto.randomBytes(32).toString('hex');
    const refreshToken = crypto.randomBytes(32).toString('hex');
    accessTokens.set(sha256(accessToken), {
        userId: user.id,
        deviceId: device.id,
        expiresAt: Date.now() + 15 * 60 * 1000
    });
    refreshTokens.set(sha256(refreshToken), {
        userId: user.id,
        deviceId: device.id,
        expiresAt: Date.now() + 30 * 24 * 60 * 60 * 1000
    });
    return { accessToken, refreshToken };
}

function getDevice(userId, deviceId) {
    return devices.get(userId)?.get(deviceId) || null;
}

function registerDevice(userId, input) {
    const list = devices.get(userId) || new Map();
    devices.set(userId, list);
    const id = typeof input?.id === 'string' && input.id.length >= 8
        ? input.id.slice(0, 64)
        : randomId();
    let device = list.get(id);
    if (device) {
        if (device.revokedAt) return { error: 'device_revoked' };
        device.name = typeof input?.name === 'string' ? input.name.slice(0, 64) : device.name;
        device.platform = typeof input?.platform === 'string' ? input.platform.slice(0, 32) : device.platform;
        device.lastSeenAt = nowIso();
        return { device };
    }
    device = {
        id,
        name: typeof input?.name === 'string' ? input.name.slice(0, 64) : '未命名设备',
        platform: typeof input?.platform === 'string' ? input.platform.slice(0, 32) : 'unknown',
        createdAt: nowIso(),
        lastSeenAt: nowIso(),
        revokedAt: null
    };
    list.set(id, device);
    return { device };
}

function validEmail(value) {
    return typeof value === 'string'
        && value.length <= 254
        && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value);
}

function validPassword(value) {
    return typeof value === 'string' && value.length >= 10 && value.length <= 128;
}

function userItems(userId) {
    const map = items.get(userId) || new Map();
    items.set(userId, map);
    return map;
}

function totalBytes(userId) {
    let total = 0;
    for (const item of userItems(userId).values()) {
        if (!item.deleted) total += Buffer.byteLength(item.ciphertext || '', 'utf8');
    }
    return total;
}

function nextSeq(userId) {
    const seq = (cursors.get(userId) || 0) + 1;
    cursors.set(userId, seq);
    return seq;
}

function requireAuth(req, res) {
    const session = authenticate(req);
    if (!session) {
        fail(res, 401, 'invalid_credentials', '访问令牌无效或已过期');
        return null;
    }
    return session;
}

async function handle(req, res) {
    const url = new URL(req.url, 'http://localhost');
    const path = url.pathname;
    const method = req.method || 'GET';
    const ip = (req.headers['x-forwarded-for'] || '').split(',')[0].trim()
        || req.socket.remoteAddress || 'unknown';

    const globalLimit = hitRateLimit(ip, 'global', 300, 60_000);
    if (!globalLimit.allowed) {
        return json(res, 429, { code: 'rate_limited', message: '请求过于频繁' }, {
            ...rateHeaders(globalLimit),
            'Retry-After': '60'
        });
    }

    res.setHeader('RateLimit-Limit', String(globalLimit.limit));
    res.setHeader('RateLimit-Remaining', String(globalLimit.remaining));
    res.setHeader('RateLimit-Reset', String(globalLimit.resetSeconds));

    if (method === 'OPTIONS') {
        res.writeHead(204);
        return res.end();
    }

    if (method === 'GET' && (path === '/' || path === '/healthz')) {
        return json(res, 200, {
            ok: true,
            name: 'pcl-next-account-prototype',
            mode: 'prototype',
            time: nowIso()
        });
    }

    if (method === 'GET' && path === '/v1/meta') {
        return json(res, 200, {
            name: 'pcl-next-account-prototype',
            version: '0.1.0',
            prototype: true,
            persistence: 'memory',
            registrationEnabled: true,
            readOnly: false,
            limits: {
                maxBodyBytes: MAX_BODY,
                maxItems: MAX_ITEMS,
                maxItemBytes: MAX_ITEM_BYTES,
                maxTotalBytes: MAX_TOTAL_BYTES
            },
            warnings: [
                '内存存储：进程重启或重新部署即丢失全部数据',
                '禁止输入真实密码、真实微软令牌或任何真实凭证',
                '不发送验证邮件，未实现 TOTP；仅用于协议联调'
            ]
        });
    }

    if (method === 'POST' && path === '/v1/auth/register') {
        const authLimit = hitRateLimit(ip, 'register', 10, 60_000);
        if (!authLimit.allowed) {
            return json(res, 429, { code: 'rate_limited', message: '注册过于频繁' }, {
                ...rateHeaders(authLimit),
                'Retry-After': '60'
            });
        }
        const body = await readJson(req);
        if (!validEmail(body.email) || !validPassword(body.password)) {
            return fail(res, 400, 'invalid_request', '邮箱或密码格式不合法');
        }
        const email = body.email.toLowerCase();
        if (!usersByEmail.has(email)) {
            const salt = crypto.randomBytes(16).toString('hex');
            const user = {
                id: crypto.randomUUID(),
                email,
                passwordSalt: salt,
                passwordHash: passwordHash(body.password, salt),
                createdAt: nowIso()
            };
            usersByEmail.set(email, user);
            usersById.set(user.id, user);
            vaults.set(user.id, { schemeVersion: 1, passwordWrap: null, recoveryWrap: null });
        }
        // 无论邮箱是否已存在都返回同一响应，避免枚举。
        return json(res, 202, {
            requestId: randomId(),
            verification: 'prototype-skipped',
            note: '原型不发送验证邮件，账号可直接登录'
        });
    }

    if (method === 'POST' && path === '/v1/auth/login') {
        const authLimit = hitRateLimit(ip, 'login', 20, 60_000);
        if (!authLimit.allowed) {
            return json(res, 429, { code: 'rate_limited', message: '登录尝试过于频繁' }, {
                ...rateHeaders(authLimit),
                'Retry-After': '60'
            });
        }
        const body = await readJson(req);
        if (!validEmail(body.email) || typeof body.password !== 'string') {
            return fail(res, 400, 'invalid_request', '缺少邮箱或密码');
        }
        const user = usersByEmail.get(body.email.toLowerCase());
        if (!user || !safeEqualHex(user.passwordHash, passwordHash(body.password, user.passwordSalt))) {
            return fail(res, 401, 'invalid_credentials', '邮箱或密码错误');
        }
        const result = registerDevice(user.id, body.device);
        if (result.error === 'device_revoked') {
            return fail(res, 403, 'device_revoked', '该设备已被撤销');
        }
        const tokens = issueTokens(user, result.device);
        return json(res, 200, {
            userId: user.id,
            accessToken: tokens.accessToken,
            accessExpiresIn: 900,
            refreshToken: tokens.refreshToken,
            refreshExpiresIn: 2592000,
            totpEnabled: false
        });
    }

    if (method === 'POST' && path === '/v1/auth/refresh') {
        const body = await readJson(req);
        if (typeof body.refreshToken !== 'string') {
            return fail(res, 400, 'invalid_request', '缺少刷新令牌');
        }
        const hash = sha256(body.refreshToken);
        const session = refreshTokens.get(hash);
        if (!session || session.expiresAt <= Date.now()) {
            refreshTokens.delete(hash);
            return fail(res, 401, 'token_expired', '刷新令牌无效或已过期');
        }
        const user = usersById.get(session.userId);
        const device = getDevice(session.userId, session.deviceId);
        if (!user || !device || device.revokedAt) {
            refreshTokens.delete(hash);
            return fail(res, 403, 'device_revoked', '设备已撤销');
        }
        refreshTokens.delete(hash); // 轮换：旧令牌立即失效
        const tokens = issueTokens(user, device);
        return json(res, 200, {
            accessToken: tokens.accessToken,
            accessExpiresIn: 900,
            refreshToken: tokens.refreshToken,
            refreshExpiresIn: 2592000
        });
    }

    if (method === 'POST' && path === '/v1/auth/logout') {
        const session = requireAuth(req, res);
        if (!session) return;
        for (const [hash, entry] of refreshTokens) {
            if (entry.userId === session.user.id && entry.deviceId === session.device.id) {
                refreshTokens.delete(hash);
            }
        }
        res.writeHead(204, { 'Access-Control-Allow-Origin': '*' });
        return res.end();
    }

    if (method === 'GET' && path === '/v1/vault') {
        const session = requireAuth(req, res);
        if (!session) return;
        return json(res, 200, vaults.get(session.user.id));
    }

    if (method === 'PUT' && path === '/v1/vault') {
        const session = requireAuth(req, res);
        if (!session) return;
        const body = await readJson(req);
        if (body.schemeVersion !== 1
            || typeof body.passwordWrap !== 'string'
            || body.passwordWrap.length > 8192
            || (body.recoveryWrap != null && typeof body.recoveryWrap !== 'string')) {
            return fail(res, 400, 'invalid_request', '保险库包裹格式不合法');
        }
        const vault = {
            schemeVersion: 1,
            passwordWrap: body.passwordWrap,
            recoveryWrap: body.recoveryWrap || null
        };
        vaults.set(session.user.id, vault);
        return json(res, 200, vault);
    }

    if (method === 'GET' && path === '/v1/devices') {
        const session = requireAuth(req, res);
        if (!session) return;
        const list = Array.from(devices.get(session.user.id)?.values() || []);
        return json(res, 200, { devices: list });
    }

    const deviceMatch = /^\/v1\/devices\/([^/]+)$/.exec(path);
    if (method === 'DELETE' && deviceMatch) {
        const session = requireAuth(req, res);
        if (!session) return;
        const deviceId = decodeURIComponent(deviceMatch[1]);
        const device = getDevice(session.user.id, deviceId);
        if (!device) return fail(res, 404, 'not_found', '设备不存在');
        device.revokedAt = nowIso();
        for (const [hash, entry] of refreshTokens) {
            if (entry.userId === session.user.id && entry.deviceId === deviceId) {
                refreshTokens.delete(hash);
            }
        }
        res.writeHead(204, { 'Access-Control-Allow-Origin': '*' });
        return res.end();
    }

    if (method === 'GET' && path === '/v1/sync/changes') {
        const session = requireAuth(req, res);
        if (!session) return;
        const cursor = Number(url.searchParams.get('cursor') || '0');
        const limitRaw = Number(url.searchParams.get('limit') || '200');
        if (!Number.isInteger(cursor) || cursor < 0) {
            return fail(res, 400, 'invalid_request', 'cursor 不合法');
        }
        const limit = Number.isInteger(limitRaw) ? Math.min(Math.max(limitRaw, 1), 500) : 200;
        const all = Array.from(userItems(session.user.id).values())
            .filter(item => item.seq > cursor)
            .sort((a, b) => a.seq - b.seq);
        const page = all.slice(0, limit);
        const nextCursor = page.length > 0 ? page[page.length - 1].seq : cursor;
        return json(res, 200, {
            cursor: nextCursor,
            hasMore: all.length > page.length,
            items: page.map(item => ({
                itemId: item.itemId,
                kind: item.kind,
                version: item.version,
                deleted: item.deleted,
                ciphertext: item.deleted ? '' : item.ciphertext,
                updatedAt: item.updatedAt
            }))
        });
    }

    const itemMatch = /^\/v1\/sync\/items\/([^/]+)$/.exec(path);
    if (method === 'PUT' && itemMatch) {
        const session = requireAuth(req, res);
        if (!session) return;
        const itemId = decodeURIComponent(itemMatch[1]);
        if (!itemId || itemId.length > 128 || itemId.includes('|')) {
            return fail(res, 400, 'invalid_request', 'itemId 不合法');
        }
        const expected = Number(req.headers['if-match']);
        if (!Number.isInteger(expected) || expected < 0) {
            return fail(res, 400, 'invalid_request', '缺少合法的 If-Match');
        }
        const body = await readJson(req);
        if (typeof body.kind !== 'string' || typeof body.ciphertext !== 'string') {
            return fail(res, 400, 'invalid_request', '缺少 kind 或 ciphertext');
        }
        const bytes = Buffer.byteLength(body.ciphertext, 'utf8');
        if (bytes > MAX_ITEM_BYTES) {
            return fail(res, 413, 'quota_exceeded', '单条密文超过 64 KB');
        }
        const map = userItems(session.user.id);
        const current = map.get(itemId);
        if (!current && expected !== 0) {
            return fail(res, 409, 'conflict', '条目不存在或版本不匹配');
        }
        if (current && current.version !== expected) {
            return json(res, 409, {
                code: 'conflict',
                message: '版本冲突',
                requestId: randomId(),
                current: {
                    itemId: current.itemId,
                    kind: current.kind,
                    version: current.version,
                    deleted: current.deleted,
                    ciphertext: current.deleted ? '' : current.ciphertext,
                    updatedAt: current.updatedAt
                }
            });
        }
        if (!current && map.size >= MAX_ITEMS) {
            return fail(res, 413, 'quota_exceeded', '条目数量超过上限');
        }
        const previousBytes = current && !current.deleted ? Buffer.byteLength(current.ciphertext, 'utf8') : 0;
        if (totalBytes(session.user.id) - previousBytes + bytes > MAX_TOTAL_BYTES) {
            return fail(res, 413, 'quota_exceeded', '总字节数超过上限');
        }
        const version = current ? current.version + 1 : 1;
        const record = {
            itemId,
            kind: body.kind.slice(0, 32),
            version,
            deleted: false,
            ciphertext: body.ciphertext,
            updatedAt: nowIso(),
            seq: nextSeq(session.user.id)
        };
        map.set(itemId, record);
        return json(res, 200, { version, seq: record.seq });
    }

    if (method === 'DELETE' && itemMatch) {
        const session = requireAuth(req, res);
        if (!session) return;
        const itemId = decodeURIComponent(itemMatch[1]);
        const expected = Number(req.headers['if-match']);
        if (!Number.isInteger(expected) || expected < 0) {
            return fail(res, 400, 'invalid_request', '缺少合法的 If-Match');
        }
        const map = userItems(session.user.id);
        const current = map.get(itemId);
        if (!current) return fail(res, 404, 'not_found', '条目不存在');
        if (current.version !== expected) {
            return fail(res, 409, 'conflict', '版本冲突');
        }
        const record = {
            ...current,
            version: current.version + 1,
            deleted: true,
            ciphertext: '',
            updatedAt: nowIso(),
            seq: nextSeq(session.user.id)
        };
        map.set(itemId, record);
        return json(res, 200, { version: record.version, deleted: true, seq: record.seq });
    }

    return fail(res, 404, 'not_found', '接口不存在');
}

const server = http.createServer((req, res) => {
    const start = Date.now();
    handle(req, res)
        .catch(error => {
            if (error?.code === 'too_large') {
                return fail(res, 413, 'quota_exceeded', '请求体超过 64 KB');
            }
            if (error?.code === 'bad_json') {
                return fail(res, 400, 'invalid_request', '请求体不是合法 JSON');
            }
            console.error('unhandled', error?.message || error);
            if (!res.headersSent) fail(res, 500, 'internal', '服务端错误');
        })
        .finally(() => {
            console.log(`${new Date().toISOString()} ${req.method} ${req.url} ${res.statusCode} ${Date.now() - start}ms`);
        });
});

server.listen(PORT, '0.0.0.0', () => {
    console.log(`pcl-next account prototype listening on 0.0.0.0:${PORT}`);
});

process.on('SIGTERM', () => server.close(() => process.exit(0)));
process.on('SIGINT', () => server.close(() => process.exit(0)));
