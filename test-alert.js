const fs = require('fs');
const control = require('./control');
const mode = process.argv[2];
const keepAlive = setInterval(() => {}, 1000);
control.on('exitRequested', () => process.exit(17));
(async () => {
    let message = 'Zażółć gęślą jaźń\nThis message does not stop the application.';
    if (mode === 'startup-error') message = 'The application could not start.';
    fs.writeFileSync('message', message);
    if (mode.startsWith('notify')) {
        const assert = require('node:assert/strict');
        await assert.rejects(control.notify(''), TypeError);
        await assert.rejects(control.notify('x'.repeat(256)), TypeError);
        await assert.rejects(control.notify(message, { title: 'x'.repeat(64) }), TypeError);
        await assert.rejects(control.notify(message, { type: 'invalid' }), TypeError);
        const options = mode === 'notify' ? undefined : { title: 'Micro Launcher test', type: 'warning' };
        assert.equal(await control.notify(message, options), true);
        fs.writeFileSync('ack', String(process.pid));
        return;
    }
    if (!await control.alert(message)) throw new Error('Alert was not acknowledged.');
    fs.writeFileSync('ack', String(process.pid));
    if (mode === 'startup-error') process.exit(1);
})().catch(error => { console.error(error); clearInterval(keepAlive); process.exit(2); });
