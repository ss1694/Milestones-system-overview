// Login and first-time setup (login.html, setup.html). Reachable without login, so it only talks to /api/login and /api/setup.
const form = document.getElementById('auth-form');
const error = document.getElementById('auth-error');
form.addEventListener('submit', async e => {
  e.preventDefault();
  const setup = form.dataset.mode === 'setup';
  const body = { username: form.username.value.trim(), password: form.password.value };
  if (setup) {
    body.confirm = form.confirm.value;
    if (body.password !== body.confirm) { error.textContent = 'The passwords do not match'; return; }
  }
  error.textContent = '';
  form.querySelector('button').disabled = true;
  try {
    const r = await fetch(setup ? '/api/setup' : '/api/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    if (r.ok) { location.href = '/'; return; }
    if (r.status === 409) { location.href = '/login.html'; return; }
    error.textContent = (await r.json().catch(() => null))?.error || r.statusText;
    if (!setup) form.password.value = '';
  } catch (err) { error.textContent = err.message; }
  form.querySelector('button').disabled = false;
});
