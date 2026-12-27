import http from 'node:http'; import fs from 'node:fs'; import path from 'node:path';
const [,, dist, port, api] = process.argv;
const root = path.resolve(dist); // forward slashes on Windows would never match the joined file paths
const types = {'.html':'text/html','.js':'text/javascript','.css':'text/css','.svg':'image/svg+xml','.png':'image/png','.woff2':'font/woff2','.json':'application/json','.ico':'image/x-icon'};
http.createServer((req,res)=>{
  let p = decodeURIComponent(req.url.split('?')[0]);
  if (p === '/config.js') { res.setHeader('content-type','text/javascript'); return res.end(`window.__LARI_CONFIG__ = { apiUrl: '${api}' };`); }
  let f = path.join(root, p);
  if (!f.startsWith(root) || !fs.existsSync(f) || fs.statSync(f).isDirectory()) f = path.join(root, 'index.html');
  res.setHeader('content-type', types[path.extname(f)] || 'application/octet-stream');
  fs.createReadStream(f).pipe(res);
}).listen(Number(port), '127.0.0.1');
