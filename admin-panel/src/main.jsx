import React, { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import {
  Activity, ArrowRight, Cable, ChevronLeft, ChevronRight, CircleAlert, ClipboardList, Crown,
  Gauge, Laptop, LayoutDashboard, LogOut, Plus, RefreshCw, Search, Server, Settings,
  ShieldCheck, Users, X,
} from 'lucide-react';
import { api, login, logout } from './api';
import './style.css';

const pages = [
  ['dashboard', 'Обзор', LayoutDashboard], ['users', 'Пользователи', Users],
  ['vip', 'VIP-подписки', Crown], ['servers', 'VPN-серверы', Server],
  ['devices', 'Устройства', Laptop], ['peers', 'Пиры WireGuard', Cable],
  ['events', 'Подключения', Activity], ['audit', 'Аудит', ClipboardList],
  ['settings', 'Настройки', Settings],
];
const labels = {
  online: 'В сети', offline: 'Недоступен', maintenance: 'Обслуживание', disabled: 'Отключён',
  active: 'Активен', blocked: 'Заблокирован', deleted: 'Удалён', revoked: 'Отозван',
  pending: 'Ожидает', expired: 'Истёк', suspended: 'Приостановлен', cancelled: 'Отменён',
  admin: 'Администратор', vip_user: 'Пользователь', android: 'Android', windows: 'Windows', linux: 'Linux',
  connect_started: 'Начало подключения', connected: 'Подключение', disconnected: 'Отключение',
  disconnect_started: 'Начало отключения', reconnect_started: 'Переподключение',
  connection_error: 'Ошибка соединения', peer_created: 'Пир создан', peer_revoked: 'Пир отозван',
  subscription_expired: 'VIP истёк',
};
const date = (value) => value ? new Date(value).toLocaleString('ru-RU', { dateStyle: 'medium', timeStyle: 'short' }) : '—';
const localTime = (value) => {
  const time = new Date(value);
  return new Date(time - time.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
};
const endpoint = (server) => server.hostname + ':' + server.wireguard_port;
const empty = '—';
const batch = 30;

function Wordmark() {
  return <div className="brand"><div className="brand-icon"><ShieldCheck size={23} /></div><strong>L0re<span>VPN</span></strong></div>;
}

function Notice({ value }) {
  return value && <div className="notice" role="alert"><CircleAlert size={18} />{value}</div>;
}

function Login({ onLogin }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  async function submit(event) {
    event.preventDefault();
    const data = new FormData(event.currentTarget);
    setBusy(true);
    setError('');
    try {
      onLogin(await login(data.get('login'), data.get('password')));
    } catch (failure) {
      setError(failure.message);
    } finally {
      setBusy(false);
    }
  }
  return <main className="login-page"><section className="login-card">
    <Wordmark />
    <h1>Панель управления</h1>
    <p>Войдите с аккаунтом администратора.</p>
    <Notice value={error} />
    <form onSubmit={submit}>
      <Field name="login" label="Логин" autoComplete="username" required />
      <Field name="password" label="Пароль" type="password" autoComplete="current-password" required />
      <button className="primary login-button" disabled={busy}>{busy ? 'Вход…' : 'Войти'} <ArrowRight size={17} /></button>
    </form>
  </section></main>;
}

function Badge({ value }) {
  return <span className={'badge ' + value}>{labels[value] || value || empty}</span>;
}

function Button({ children, primary = false, ...props }) {
  return <button type="button" className={primary ? 'primary' : 'secondary'} {...props}>{children}</button>;
}

function Field({ label, ...props }) {
  return <label className="field">{label}<input {...props} /></label>;
}

function Select({ label, options, ...props }) {
  return <label className="field">{label}<select {...props}>
    {options.map(([value, name]) => <option key={value} value={value}>{name}</option>)}
  </select></label>;
}

const options = (values) => values.map((value) => [value, labels[value] ?? value]);

function Modal({ title, children, onClose, onSave }) {
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    const handle = (event) => { if (event.key === 'Escape' && !busy) onClose(); };
    window.addEventListener('keydown', handle);
    return () => window.removeEventListener('keydown', handle);
  }, [busy, onClose]);
  async function submit(event) {
    event.preventDefault();
    setBusy(true);
    setError('');
    try {
      await onSave(Object.fromEntries(new FormData(event.currentTarget)));
      onClose();
    } catch (failure) {
      setError(failure.message);
    } finally {
      setBusy(false);
    }
  }
  return <div className="modal-wrap"><section className="modal" role="dialog" aria-modal="true" aria-labelledby="modal-title">
    <div className="section-title"><h2 id="modal-title">{title}</h2><Button aria-label="Закрыть" onClick={onClose}><X size={18} /></Button></div>
    <Notice value={error} />
    <form onSubmit={submit}>{children}
      <div className="modal-actions"><Button onClick={onClose}>Отмена</Button><button className="primary" disabled={busy}>{busy ? 'Сохранение…' : 'Сохранить'}</button></div>
    </form>
  </section></div>;
}

function Table({ columns, rows, ariaLabel }) {
  return <div className="table-scroll"><table aria-label={ariaLabel}><thead><tr>
    {columns.map(([label], index) => <th key={index}>{label}</th>)}
  </tr></thead><tbody>
    {rows.length ? rows.map((row) => <tr key={row.id}>{columns.map(([, render], index) => <td key={index}>{render(row) ?? empty}</td>)}</tr>)
      : <tr><td colSpan={columns.length} className="empty">Записей пока нет</td></tr>}
  </tbody></table></div>;
}

function Overview({ data }) {
  const metrics = [
    ['Пользователи', data.metrics.users, Users], ['Активные VIP', data.metrics.active_vip, Crown],
    ['Серверы в сети', data.metrics.online_servers, Server],
    ['Устройства с handshake', data.metrics.connected_devices, Laptop],
    ['Ошибки за сутки', data.metrics.connection_errors, CircleAlert],
  ];
  return <>
    <div className="metrics">{metrics.map(([title, value, Icon]) => <article key={title} className="metric">
      <Icon size={20} /><span>{title}</span><strong>{value ?? empty}</strong>
    </article>)}</div>
    <div className="overview-grid">
      <section className="panel"><div className="section-title"><h2><Server size={19} /> Состояние серверов</h2></div>
        {data.servers.length ? data.servers.map((row) => <div className="server-row" key={row.id}>
          <div className="server-icon"><Server size={20} /></div>
          <div className="server-name"><strong>{row.name}</strong><small>{row.city}, {row.country} · {endpoint(row)}</small></div>
          <Badge value={row.status} />
          <div className="load"><div title="Нагрузка ОС"><span style={{ width: (row.load_percent ?? 0) + '%' }} /></div><small>{row.load_percent === null ? empty : row.load_percent + '%'}</small></div>
          <span className="ping" title="Время проверки агента">{row.ping_ms === null ? empty : row.ping_ms + ' мс'}</span>
        </div>) : <div className="empty">Серверов пока нет</div>}
      </section>
      <section className="panel"><div className="section-title"><h2><Activity size={19} /> Последние подключения</h2></div>
        {data.events.length ? data.events.map((row) => <div className="event-row" key={row.id}>
          <span className="event-mark" /><div><strong>{labels[row.event_type] ?? row.event_type}</strong><small>{row.login} · {row.server_name ?? empty}</small></div><small>{date(row.created_at)}</small>
        </div>) : <div className="empty">Событий пока нет</div>}
      </section>
    </div>
  </>;
}

function App() {
  const [account, setAccount] = useState(null);
  const [page, setPage] = useState('dashboard');
  const [data, setData] = useState(null);
  const [search, setSearch] = useState('');
  const [userStatus, setUserStatus] = useState('');
  const [userDevices, setUserDevices] = useState(null);
  const [offset, setOffset] = useState(0);
  const [reload, setReload] = useState(0);
  const [error, setError] = useState('');
  const [working, setWorking] = useState(false);
  const [modal, setModal] = useState(null);
  const paginated = !['dashboard', 'settings'].includes(page);
  const refresh = () => setReload((value) => value + 1);

  useEffect(() => {
    const expired = () => { setAccount(null); setModal(null); };
    window.addEventListener('session-ended', expired);
    return () => window.removeEventListener('session-ended', expired);
  }, []);

  useEffect(() => {
    if (!account || page === 'settings') return;
    let cancelled = false;
    const params = new URLSearchParams({ limit: batch, offset });
    if (['users', 'vip'].includes(page) && search) params.set('search', search);
    if (['users', 'vip'].includes(page) && userStatus) params.set('status', userStatus);
    if (page === 'devices' && userDevices) params.set('user_id', userDevices.id);
    const collection = { vip: 'users', events: 'connection-events', audit: 'audit-logs' }[page] ?? page;
    const load = page === 'dashboard'
      ? Promise.all([api('/admin/dashboard'), api('/admin/servers?limit=8'), api('/admin/connection-events?limit=6')])
        .then(([metrics, servers, events]) => ({ metrics, servers, events }))
      : api('/admin/' + collection + '?' + params);
    setError('');
    setData(null);
    load.then((result) => { if (!cancelled) setData(result); })
      .catch((failure) => { if (!cancelled) setError(failure.message); });
    return () => { cancelled = true; };
  }, [account, page, search, userStatus, offset, reload, userDevices]);

  if (!account) return <Login onLogin={(user) => { navigate("dashboard"); setAccount(user); }} />;

  function navigate(target, filter = null) {
    setPage(target);
    setSearch('');
    setUserStatus('');
    setUserDevices(filter);
    setOffset(0);
    setData(null);
    setError('');
    refresh();
  }

  async function mutate(path, method = 'POST', body, confirmation) {
    if (confirmation && !window.confirm(confirmation)) return;
    setWorking(true);
    try {
      await api('/admin' + path, method, body);
      refresh();
    } catch (failure) {
      setError(failure.message);
    } finally {
      setWorking(false);
    }
  }

  const action = (label, handler) => <Button disabled={working} onClick={handler}>{label}</Button>;
  const userPath = (row) => '/users/' + row.id;
  const serverPath = (row) => '/servers/' + row.id;
  const devicePath = (row) => '/devices/' + row.id;
  const actions = (...buttons) => <div className="actions">{buttons}</div>;
  const columns = {
    users: [
      ['Логин', (row) => <strong>{row.login}</strong>], ['Роль', (row) => labels[row.role]],
      ['Аккаунт', (row) => <Badge value={row.status} />], ['VIP', (row) => <Badge value={row.vip_status} />],
      ['Последний вход', (row) => date(row.last_login_at)],
      ['Действия', (row) => row.status !== 'deleted' && actions(
        action('Изменить', () => setModal({ type: 'user', row })),
        action('VIP', () => setModal({ type: 'vip', row })),
        action('Устройства', () => navigate('devices', row)),
        action('Отключить', () => mutate(userPath(row) + '/disconnect', 'POST', undefined, 'Отключить соединения пользователя?')),
        action(row.status === 'blocked' ? 'Разблокировать' : 'Блокировать', () => mutate(userPath(row) + (row.status === 'blocked' ? '/unblock' : '/block'))),
        action('Удалить', () => mutate(userPath(row), 'DELETE', undefined, 'Удалить учётную запись?')),
      )],
    ],
    vip: [
      ['Логин', (row) => <strong>{row.login}</strong>], ['VIP', (row) => <Badge value={row.vip_status} />],
      ['Начало', (row) => date(row.starts_at)], ['Окончание', (row) => date(row.expires_at)],
      ['Действия', (row) => row.status !== 'deleted' && actions(
        action(row.expires_at ? 'Изменить срок' : 'Назначить', () => setModal({ type: 'vip', row })),
        row.expires_at && action('Отменить VIP', () => mutate(userPath(row) + '/vip', 'DELETE', undefined, 'Отменить VIP и отключить соединения?')),
      )],
    ],
    servers: [
      ['Сервер', (row) => <strong>{row.name}</strong>], ['Локация', (row) => row.city + ', ' + row.country],
      ['Endpoint', (row) => <code>{endpoint(row)}</code>], ['IP', (row) => row.current_ip],
      ['Состояние', (row) => <Badge value={row.status} />], ['Нагрузка ОС', (row) => row.load_percent !== null && row.load_percent + '%'],
      ['Проверка агента', (row) => row.ping_ms === null ? empty : row.ping_ms + ' мс'],
      ['Проверен', (row) => date(row.last_health_check_at)],
      ['Действия', (row) => actions(
        action('Изменить', () => setModal({ type: 'server', row })),
        action('Проверить', () => mutate(serverPath(row) + '/health-check')),
        action(row.is_active ? 'Отключить' : 'Включить', () => mutate(serverPath(row) + (row.is_active ? '/disable' : '/enable'))),
        action('Удалить', () => mutate(serverPath(row), 'DELETE', undefined, 'Удалить VPN-сервер?')),
      )],
    ],
    devices: [
      ['Устройство', (row) => <strong>{row.device_name}</strong>], ['Платформа', (row) => labels[row.platform]],
      ['Состояние', (row) => <Badge value={row.revoked_at ? 'revoked' : 'active'} />],
      ['Активность', (row) => date(row.last_seen_at)], ['Последний IP', (row) => row.last_ip],
      ['Действия', (row) => action(row.revoked_at ? 'Восстановить' : 'Отозвать', () => mutate(devicePath(row) + (row.revoked_at ? '/restore' : '/revoke')))],
    ],
    peers: [
      ['Устройство', (row) => row.device_name], ['Сервер', (row) => row.server_name],
      ['Адрес', (row) => <code>{row.allowed_ip}</code>], ['Состояние', (row) => <Badge value={row.status} />],
      ['Handshake', (row) => date(row.last_handshake_at)], ['Аренда до', (row) => date(row.lease_expires_at)],
      ['Действия', (row) => !row.blocked_at && action('Отозвать', () => mutate('/peers/' + row.id + '/revoke', 'POST', undefined, 'Отозвать этот пир WireGuard?'))],
    ],
    events: [
      ['Время', (row) => date(row.created_at)], ['Пользователь', (row) => row.login],
      ['Сервер', (row) => row.server_name], ['Событие', (row) => labels[row.event_type] ?? row.event_type],
      ['Код ошибки', (row) => row.error_code],
    ],
    audit: [
      ['Время', (row) => date(row.created_at)], ['Администратор', (row) => row.admin_login],
      ['Действие', (row) => <code>{row.action}</code>], ['Объект', (row) => row.target_type],
      ['ID', (row) => <code>{row.target_id ?? empty}</code>],
    ],
  };
  const title = pages.find(([id]) => id === page)[1];
  async function save(form) {
    const { type, row } = modal;
    if (type === 'user') {
      if (!row) {
        await api('/admin/users', 'POST', form);
      } else {
        const changes = {};
        if (form.login !== row.login) changes.login = form.login;
        if (form.password) changes.password = form.password;
        if (Object.keys(changes).length) await api('/admin/users/' + row.id, 'PATCH', changes);
      }
    }
    if (type === 'vip') {
      await api('/admin/users/' + row.id + '/vip', 'POST', {
        ...form, starts_at: new Date(form.starts_at).toISOString(), expires_at: new Date(form.expires_at).toISOString(),
      });
    }
    if (type === 'server') await api('/admin/servers' + (row ? '/' + row.id : ''), row ? 'PATCH' : 'POST', {
      ...form, country: form.country.toUpperCase(), current_ip: form.current_ip || null,
      wireguard_port: Number(form.wireguard_port), is_active: form.status !== 'disabled',
    });
    refresh();
  }
  const editing = modal?.row;

  return <div className="shell">
    <aside className="sidebar"><Wordmark /><nav aria-label="Разделы панели">
      {pages.map(([id, label, Icon]) => <button key={id} type="button" onClick={() => navigate(id)} className={page === id ? 'selected' : ''}>
        <Icon size={18} />{label}
      </button>)}
    </nav>
      <div className="account"><div className="avatar">{account.login[0].toUpperCase()}</div><div><strong>{account.login}</strong><small>Администратор</small></div>
        <button className="icon-button" aria-label="Выйти" type="button" onClick={async () => {
          try { await logout(); } finally { setAccount(null); setModal(null); }
        }}><LogOut size={18} /></button>
      </div>
    </aside>
    <main className="workspace">
      <header className="page-head"><div className="page-title"><Gauge size={23} /><h1>{title}</h1></div>
        <div className="tools">
          {page !== 'settings' && <Button onClick={refresh}><RefreshCw size={17} /> Обновить</Button>}
          {page === 'users' && <Button primary onClick={() => setModal({ type: 'user' })}><Plus size={18} /> Создать аккаунт</Button>}
          {page === 'servers' && <Button primary onClick={() => setModal({ type: 'server' })}><Plus size={18} /> Сервер</Button>}
        </div>
      </header>
      <Notice value={error} />
      {page === 'dashboard' && data && <Overview data={data} />}
      {page === 'settings' && <section className="panel settings"><h2>Учётная запись</h2><p>{account.login}</p><p><a href="/api/docs">Документация API <ArrowRight size={15} /></a></p><p><a href="/api/legal/terms">Условия использования <ArrowRight size={15} /></a></p><p><a href="/api/legal/privacy">Конфиденциальность <ArrowRight size={15} /></a></p></section>}
      {paginated && <section className="panel">
        {['users', 'vip'].includes(page) && <div className="filters">
          <label className="search"><Search size={17} /><input type="search" aria-label="Поиск по логину" placeholder="Поиск по логину" value={search} onChange={(event) => { setSearch(event.target.value); setOffset(0); }} /></label>
          <Select label="Статус аккаунта" options={[[ '', 'Все статусы'], ...options(['active', 'blocked', 'deleted'])]} value={userStatus} onChange={(event) => { setUserStatus(event.target.value); setOffset(0); }} />
        </div>}
        {page === 'devices' && userDevices && <div className="section-title"><h2>{userDevices.login}</h2><Button onClick={() => navigate('devices')}>Все устройства</Button></div>}
        {data && <Table columns={columns[page]} rows={data} ariaLabel={title} />}
        {data && <div className="pagination">
          <Button aria-label="Предыдущая страница" disabled={!offset} onClick={() => setOffset(offset - batch)}><ChevronLeft size={17} /></Button>
          <span>Страница {offset / batch + 1}</span>
          <Button aria-label="Следующая страница" disabled={data.length < batch} onClick={() => setOffset(offset + batch)}><ChevronRight size={17} /></Button>
        </div>}
      </section>}
      {!data && !error && page !== 'settings' && <div className="loading" role="status">Загрузка…</div>}
    </main>
    {modal && <Modal title={modal.type === 'vip' ? 'VIP-подписка' : (editing ? 'Редактирование' : 'Новая запись')} onClose={() => setModal(null)} onSave={save}>
      {modal.type === 'user' && <>
        <Field label="Логин" name="login" defaultValue={editing?.login}
          minLength={3} maxLength={editing ? 254 : 64}
          pattern={editing ? undefined : '[A-Za-z0-9][A-Za-z0-9._\\-]{2,63}'}
          title="3–64 символа: латинские буквы, цифры, точка, подчёркивание или дефис" required autoFocus />
        <Field label={editing ? 'Новый пароль (по желанию)' : 'Пароль'} name="password" type="password"
          minLength={12} maxLength={128} autoComplete="new-password" required={!editing} />
      </>}
      {modal.type === 'vip' && <>
        <p>{editing.login}</p>
        <Field label="Начало" name="starts_at" type="datetime-local" defaultValue={localTime(editing.starts_at ?? Date.now())} required />
        <Field label="Окончание" name="expires_at" type="datetime-local" defaultValue={localTime(editing.expires_at ?? Date.now() + 30 * 86400000)} required />
        <Select label="Статус" name="status" options={options(['active', 'pending', 'suspended', 'cancelled', 'expired'])} defaultValue={editing.expires_at ? editing.vip_status : 'active'} />
      </>}
      {modal.type === 'server' && <div className="form-grid">
        <Field label="Название" name="name" defaultValue={editing?.name} required autoFocus />
        <Field label="Страна (код)" name="country" minLength={2} maxLength={2} defaultValue={editing?.country} required />
        <Field label="Город" name="city" defaultValue={editing?.city} required />
        <Field label="Hostname" name="hostname" defaultValue={editing?.hostname} required />
        <Field label="Текущий IP" name="current_ip" defaultValue={editing?.current_ip} />
        <Field label="Порт WireGuard" name="wireguard_port" type="number" min={1} max={65535} defaultValue={editing?.wireguard_port ?? 51820} required />
        <Field label="Публичный ключ" name="public_key" minLength={44} maxLength={44} defaultValue={editing?.public_key} required />
        <Select label="Состояние" name="status" options={options(['online', 'offline', 'maintenance', 'disabled'])} defaultValue={editing?.status ?? 'offline'} />
      </div>}
    </Modal>}
  </div>;
}

createRoot(document.getElementById('root')).render(<App />);
