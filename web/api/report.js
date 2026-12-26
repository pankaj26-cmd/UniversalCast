// Free Vercel Hobby Bug Report intake + Owner review endpoint.
// © 2026 Pankaj (pankaj26-cmd) · MIT License
const reports = globalThis.__ucReports || (globalThis.__ucReports = []);

export default async function handler(req, res) {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET,POST,OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type');
  res.setHeader('Cache-Control', 'no-store');
  if (req.method === 'OPTIONS') return res.status(204).end();

  if (req.method === 'POST') {
    const body = typeof req.body === 'string' ? JSON.parse(req.body || '{}') : (req.body || {});
    const description = String(body.description || '').trim().slice(0, 2000);
    if (!description) return res.status(400).json({ ok: false, error: 'Description required' });
    const entry = {
      id: Math.random().toString(36).slice(2, 10),
      ts: Date.now(),
      appVersion: String(body.appVersion || '2.0.0').slice(0, 24),
      platform: String(body.platform || 'Unknown').slice(0, 24),
      deviceName: String(body.deviceName || 'Device').slice(0, 64),
      description,
      mimeType: String(body.mimeType || 'image/jpeg').slice(0, 40),
      screenshotBase64: String(body.screenshotBase64 || '').slice(0, 3_500_000)
    };
    reports.unshift(entry);
    if (reports.length > 30) reports.pop();
    return res.status(200).json({ ok: true, id: entry.id });
  }

  if (req.method === 'GET') {
    const slim = req.query?.slim === '1';
    const items = reports.map(r => slim
      ? { id: r.id, ts: r.ts, appVersion: r.appVersion, platform: r.platform, deviceName: r.deviceName, description: r.description, hasScreenshot: Boolean(r.screenshotBase64) }
      : r);
    return res.status(200).json({ count: reports.length, items });
  }

  return res.status(405).json({ ok: false });
}
