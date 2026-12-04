let session;
let refreshing;
const prefix = '/api';

const messages = {
  authentication_required: 'Проверьте почту и пароль или войдите заново.',
  admin_required: 'Доступ к панели есть только у администратора.',
  email_in_use: 'Этот email уже используется.',
  server_key_in_use: 'Такой публичный ключ уже используется.',
  invalid_input: 'Проверьте введённые данные.',
  rate_limit: 'Слишком много запросов. Повторите через минуту.',
  user_deleted: 'Учётная запись удалена.',
  cannot_disable_self: 'Свою учётную запись нельзя заблокировать или удалить.',
};

async function send(path, method = 'GET', body, token) {
  const headers = { Accept: 'application/json' };
  if (token) headers.Authorization = 'Bearer ' + token;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const response = await fetch(prefix + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const result = response.status === 204 ? undefined : await response.json().catch(() => undefined);
  if (!response.ok) {
    const error = new Error(messages[result?.detail] ?? 'Запрос не выполнен. Повторите попытку.');
    error.status = response.status;
    throw error;
  }
  return result;
}

export async function login(email, password) {
  session = await send('/auth/login', 'POST', { email, password });
  const account = await api('/me');
  if (account.role !== 'admin') {
    await logout();
    throw new Error(messages.admin_required);
  }
  return account;
}

export async function logout() {
  try {
    await api('/auth/logout', 'POST');
  } finally {
    session = undefined;
  }
}

export async function api(path, method, body) {
  const original = session;
  try {
    return await send(path, method, body, original?.access_token);
  } catch (error) {
    if (error.status !== 401 || !original?.refresh_token) throw error;
    if (original === session) {
      refreshing ??= send('/auth/refresh', 'POST', { refresh_token: original.refresh_token })
        .then((tokens) => { if (session === original) session = tokens; })
        .catch((failure) => {
          session = undefined;
          window.dispatchEvent(new Event('session-ended'));
          throw failure;
        })
        .finally(() => { refreshing = undefined; });
      await refreshing;
    }
    return send(path, method, body, session?.access_token);
  }
}
