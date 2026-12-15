const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const [assets, work] = process.argv.slice(2);
http.createServer((req,res) => {
  const mode = fs.readFileSync(path.join(work,'mode'),'utf8').trim();
  const name = req.url.slice(1);
  fs.appendFileSync(path.join(work,'requests'), name+'\n');
  if (name==='latest') return res.end(JSON.stringify({tag_name:mode==='same'?'v2.99.0':'v3.0.0',draft:false,prerelease:false,body:'Local launcher update integration test'}));
  if (!['launcher-update.json','launcher-update.sig','launcher-win-x64.zip'].includes(name)) {res.writeHead(404);return res.end();}
  const data=fs.readFileSync(path.join(assets,name));
  if ((mode==='bad-signature' && name.endsWith('.sig')) || (mode==='bad-zip' && name.endsWith('.zip'))) data[0]^=1;
  res.end(data);
}).listen(0,'127.0.0.1',function(){fs.writeFileSync(path.join(work,'port'),String(this.address().port));});
