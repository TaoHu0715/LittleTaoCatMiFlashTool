const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../../源码/Services/WebUiBridge.cs'), 'utf8');
const script = source.split('public const string ShimScript = """')[1].split('""";')[0];
const posted = [];
let receive;
const context = {
  console, setTimeout, clearTimeout,
  chrome: { webview: {
    postMessage: text => posted.push(JSON.parse(text)),
    addEventListener: (name, callback) => { assert.equal(name, 'message'); receive = callback; }
  }}
};
context.window = context;
vm.createContext(context);
vm.runInContext(script, context);
async function reply(message, result) {
  receive({data: {id: message.id, result}});
  await Promise.resolve();
  await Promise.resolve();
}
async function run() {
  let result;
  context.exec_callback = (...args) => result = args;
  context.ksu.exec('cat /data/adb/device_faker/config/config.toml', '{}', 'exec_callback');
  const cat = posted.at(-1);
  assert.equal(cat.method, 'exec');
  await reply(cat, {errno: 0, stdout: '[templates.real]\nmodel="手机模板"', stderr: ''});
  assert.equal(result[0], 0);
  assert.match(result[1], /手机模板/);
  const events = [];
  context.spawn_callback = {
    stdout: {emit: (...args) => events.push(['stdout', ...args])},
    stderr: {emit: (...args) => events.push(['stderr', ...args])},
    emit: (...args) => events.push(args)
  };
  context.ksu.spawn('pm', '["list","packages","-3"]', '{}', 'spawn_callback');
  const packages = posted.at(-1);
  assert.equal(packages.method, 'spawn');
  assert.deepEqual(Array.from(packages.args.argv), ['list', 'packages', '-3']);
  await reply(packages, {errno: 0, stdout: 'package:com.example.real\n', stderr: 'warning'});
  assert.deepEqual(events, [['stdout', 'data', 'package:com.example.real\n'], ['stderr', 'data', 'warning'], ['exit', 0]]);
  assert.equal(typeof context.ksu.listPackages, 'undefined', 'Do not advertise a Promise where the native SDK requires a synchronous JSON string.');
  assert.equal(typeof context.ksu.getPackagesInfo, 'undefined', 'Do not pretend package-name strings are package metadata.');
  const pending = context.ksu.exec('pwd', {cwd: '/data/adb/modules/device_faker', env: {LANG: 'zh_CN.UTF-8'}});
  const pwd = posted.at(-1);
  assert.equal(pwd.args.opts.cwd, '/data/adb/modules/device_faker');
  await reply(pwd, {errno: 0, stdout: '/data/adb/modules/device_faker', stderr: ''});
  assert.equal((await pending).errno, 0);
  const messages = posted.length;
  vm.runInContext(script, context);
  assert.equal(posted.length, messages, 'Repeated injection is harmless.');
  context.ksu.spawn('pm', 'bad JSON', '{}', 'spawn_callback');
  await Promise.resolve();
  await Promise.resolve();
  assert.ok(events.some(e => e[0] === 'exit' && e[1] !== 0), 'Invalid parameters complete with an error instead of hanging.');
  console.log('PASS: actual WebUI shim: exec JSON options, Unicode config, native spawn object events, synchronous API fallback, errors and reinjection.');
}
run().catch(error => { console.error(error); process.exitCode = 1; });
