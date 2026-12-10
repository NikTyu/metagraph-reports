import { useEffect, useState } from 'react';
import { AlertCircle, ArrowDownToLine, ArrowRight, Clock3, Eye, FileChartColumn, FileText, FolderOpen,
  Layers3, LoaderCircle, PanelTop, RefreshCw, Save } from 'lucide-react';
import { api, download } from './contracts';
import type { Definition, FieldResult, FieldSample, Format, Job, JobEntry, Preview, Saved, SavedSummary, Template } from './contracts';
import { DefinitionEditor } from './DefinitionEditor';

type Screen = 'builder' | 'saved' | 'jobs';
type Notice = { tone: 'error' | 'success' | 'info'; text: string };
const root = '/api/reports';
const formatNames: Format[] = ['html', 'pdf', 'csv'];
const jobLabels: Record<Job['status'], string> = {
  queued: 'В очереди', processing: 'Формируется', ready: 'Готов', failed: 'Ошибка',
};
const dateFormat = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'medium', timeStyle: 'short' });
const jobStorageKey = 'metagraph-report-jobs';

function parametersOf(definition: Definition) {
  return definition.source.parameters ? JSON.stringify(definition.source.parameters, null, 2) : '';
}

function definitionWithParameters(definition: Definition, text: string): Definition {
  let parameters = null;
  if (definition.source.kind !== 'subgraph' && text.trim()) {
    try {
      parameters = JSON.parse(text);
    } catch {
      throw new Error('В параметрах Metagraph есть ошибка JSON.');
    }
    if (!parameters || typeof parameters !== 'object' || Array.isArray(parameters))
      throw new Error('Параметры Metagraph должны быть JSON-объектом.');
  }
  return { ...definition, source: { ...definition.source, parameters }, revision: definition.revision?.trim() || null };
}

function readJobs(): JobEntry[] {
  try {
    const saved = JSON.parse(localStorage.getItem(jobStorageKey) ?? '[]');
    return Array.isArray(saved) ? saved : [];
  } catch {
    return [];
  }
}

export function App() {
  const [screen, setScreen] = useState<Screen>('builder');
  const [templates, setTemplates] = useState<Template[]>([]);
  const [definition, setDefinition] = useState<Definition | null>(null);
  const [parameters, setParameters] = useState('');
  const [fields, setFields] = useState<FieldSample[]>([]);
  const [pending, setPending] = useState<string | null>('startup');
  const [notice, setNotice] = useState<Notice | null>(null);
  const [preview, setPreview] = useState<{ result: Preview; input: string } | null>(null);
  const [format, setFormat] = useState<Format>('pdf');
  const [savedId, setSavedId] = useState<string | null>(null);
  const [saved, setSaved] = useState<SavedSummary[]>([]);
  const [jobs, setJobs] = useState<JobEntry[]>(readJobs);
  const [jobStatuses, setJobStatuses] = useState<Record<string, Job>>({});

  async function perform(action: string, operation: () => Promise<void>) {
    setPending(action);
    setNotice(null);
    try {
      await operation();
    } catch (error) {
      setNotice({ tone: 'error', text: error instanceof Error ? error.message : 'Операция завершилась ошибкой.' });
    } finally {
      setPending(null);
    }
  }

  async function showPreview(current: Definition, text: string) {
    const prepared = definitionWithParameters(current, text);
    const result = await api<Preview>(`${root}/preview`, 'POST', { definition: prepared });
    setPreview({ result, input: JSON.stringify([current, text]) });
  }

  async function initialize() {
    await perform('startup', async () => {
      const catalog = await api<Template[]>(`${root}/templates`);
      setTemplates(catalog);
      const initial = catalog[0]?.definition;
      if (!initial) throw new Error('Сервер не вернул шаблоны отчётов.');
      const text = parametersOf(initial);
      setDefinition(initial);
      setParameters(text);
      await showPreview(initial, text);
    });
  }

  useEffect(() => { void initialize(); }, []);

  useEffect(() => {
    if (screen !== 'jobs' || jobs.length === 0) return;
    const controller = new AbortController();
    async function refresh() {
      const updates = await Promise.all(jobs.map(async entry => {
        try {
          return await api<Job>(`${root}/jobs/${encodeURIComponent(entry.id)}`, 'GET', undefined, controller.signal);
        } catch (error) {
          const message = error instanceof Error ? error.message : 'Не удалось получить состояние задачи.';
          return { id: entry.id, status: 'failed' as const, error: message };
        }
      }));
      if (!controller.signal.aborted)
        setJobStatuses(current => ({ ...current, ...Object.fromEntries(updates.map(item => [item.id, item])) }));
    }
    let timer: ReturnType<typeof setTimeout>;
    async function poll() {
      await refresh();
      if (!controller.signal.aborted) timer = setTimeout(poll, 1700);
    }
    void poll();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [screen, jobs]);

  function openScreen(target: Screen) {
    setScreen(target);
    setNotice(null);
    if (target === 'saved') void perform('list', async () => setSaved(await api<SavedSummary[]>(`${root}/definitions`)));
  }

  function chooseTemplate(id: string) {
    const item = templates.find(template => template.id === id);
    if (!item) return;
    const text = parametersOf(item.definition);
    setSavedId(null);
    setFields([]);
    setPreview(null);
    setDefinition(item.definition);
    setParameters(text);
    void perform('preview', () => showPreview(item.definition, text));
  }

  function loadSaved(id: string) {
    void perform('load', async () => {
      const record = await api<Saved>(`${root}/definitions/${id}`);
      const text = parametersOf(record.definition);
      setSavedId(record.id);
      setDefinition(record.definition);
      setParameters(text);
      setPreview(null);
      setFields([]);
      setScreen('builder');
      await showPreview(record.definition, text);
    });
  }

  function save() {
    if (!definition) return;
    void perform('save', async () => {
      const prepared = definitionWithParameters(definition, parameters);
      const record = await api<Saved>(savedId ? `${root}/definitions/${savedId}` : `${root}/definitions`,
        savedId ? 'PUT' : 'POST', prepared);
      setSavedId(record.id);
      setNotice({ tone: 'success', text: 'Определение отчёта сохранено.' });
    });
  }

  function discover() {
    if (!definition) return;
    void perform('fields', async () => {
      const prepared = definitionWithParameters(definition, parameters);
      const result = await api<FieldResult>(`${root}/fields`, 'POST', { source: prepared.source, revision: prepared.revision });
      setFields(result.fields);
      if (result.fields.length === 0) setNotice({ tone: 'info', text: 'В этой выборке поля не найдены. Проверьте источник и ревизию.' });
    });
  }

  function exportFile(background: boolean) {
    if (!definition) return;
    void perform(background ? 'queue' : 'export', async () => {
      const prepared = definitionWithParameters(definition, parameters);
      if (!background) {
        await download(`${root}/export/${format}`, { definition: prepared });
        return;
      }

      const queued = await api<Job>(`${root}/jobs/${format}`, 'POST', { definition: prepared });
      const entries = [{ id: queued.id, title: definition.title, format }, ...jobs].slice(0, 40);
      setJobs(entries);
      setJobStatuses(current => ({ ...current, [queued.id]: queued }));
      try { localStorage.setItem(jobStorageKey, JSON.stringify(entries)); } catch { /* The active tab still tracks the job. */ }
      setScreen('jobs');
      setNotice({ tone: 'success', text: 'Отчёт поставлен в очередь.' });
    });
  }

  const result = preview?.result;
  const stale = preview && preview.input !== JSON.stringify([definition, parameters]);
  const busy = pending !== null;

  return <div className="shell">
    <aside className="sidebar">
      <div className="brand">
        <span className="brand-icon"><Layers3 size={22} strokeWidth={2.2} /></span>
        <div><strong>Metagraph</strong><span>Простые отчёты</span></div>
      </div>
      <nav aria-label="Разделы">
        <button className={screen === 'builder' ? 'active' : ''} aria-current={screen === 'builder' ? 'page' : undefined}
          disabled={busy} onClick={() => openScreen('builder')}><FileChartColumn /> Конструктор</button>
        <button className={screen === 'saved' ? 'active' : ''} aria-current={screen === 'saved' ? 'page' : undefined}
          disabled={busy} onClick={() => openScreen('saved')}><FolderOpen /> Сохранённые</button>
        <button className={screen === 'jobs' ? 'active' : ''} aria-current={screen === 'jobs' ? 'page' : undefined}
          disabled={busy} onClick={() => openScreen('jobs')}><Clock3 /> Фоновые задачи</button>
      </nav>
      <div className="sidebar-bottom"><a href="/openapi/v1.json" target="_blank" rel="noreferrer">OpenAPI <ArrowRight size={14} /></a></div>
    </aside>
    <main>
      <header className="top">
        <div>
          <h1>{screen === 'builder' ? 'Конструктор отчётов' : screen === 'saved' ? 'Сохранённые отчёты' : 'Фоновые задачи'}</h1>
          <p>{screen === 'builder' ? 'Настройте источник, структуру и формат документа.' :
            screen === 'saved' ? 'Откройте определение, чтобы обновить данные или изменить настройки.' :
            'Готовые файлы доступны для скачивания в течение суток.'}</p>
        </div>
        {screen === 'builder' && definition &&
          <button className="button secondary" onClick={save} disabled={busy}>
            {pending === 'save' ? <LoaderCircle className="spin" /> : <Save />} {savedId ? 'Сохранить изменения' : 'Сохранить отчёт'}
          </button>}
      </header>

      {notice && <div role={notice.tone === 'error' ? 'alert' : 'status'} className={`notice ${notice.tone}`}>
        {notice.tone === 'error' && <AlertCircle size={18} />}{notice.text}
      </div>}

      {screen === 'builder' && !definition && <div className="empty panel">
        {busy ? <><LoaderCircle className="spin" /> Загрузка шаблонов…</> :
          <button className="button secondary" onClick={() => void initialize()}><RefreshCw /> Повторить загрузку</button>}
      </div>}

      {screen === 'builder' && definition && <div className="workspace">
        <DefinitionEditor definition={definition} templates={templates} parameters={parameters} fields={fields} pending={pending}
          onTemplate={chooseTemplate} onChange={next => {
            if (next.source !== definition.source || next.revision !== definition.revision) setFields([]);
            setDefinition(next);
          }} onParameters={text => { setParameters(text); setFields([]); }} onDiscover={discover} />
        <section className="preview-panel panel">
          <div className="preview-head">
            <div className="section-title"><span className="section-icon"><Eye /></span>
              <div><h2>Предпросмотр</h2><p aria-live="polite">
                {stale ? 'Настройки изменились' : result ? `Строк: ${result.rowCount}${result.truncated ? '+' : ''} · Ревизия ${result.revision}` : 'Документ ещё не сформирован'}
              </p></div>
            </div>
            <button className="button secondary compact" disabled={busy}
              onClick={() => void perform('preview', () => showPreview(definition, parameters))}>
              <RefreshCw className={pending === 'preview' || pending === 'startup' ? 'spin' : ''} /> Обновить
            </button>
          </div>
          <div className="document-frame">
            {result ? <iframe title="Предварительный просмотр отчёта" sandbox="" srcDoc={result.html} /> :
              <div className="empty"><PanelTop size={28} /> {busy ? 'Формируем документ…' : 'Обновите предпросмотр, чтобы увидеть отчёт.'}</div>}
          </div>
          <div className="export-bar">
            <div className="format-options" role="group" aria-label="Формат файла">
              {formatNames.map(item => <button key={item} type="button" onClick={() => setFormat(item)}
                aria-pressed={item === format} disabled={busy}>{item.toUpperCase()}</button>)}
            </div>
            <div className="export-actions">
              <button className="button secondary" onClick={() => exportFile(true)} disabled={busy}><Clock3 /> В фон</button>
              <button className="button primary" onClick={() => exportFile(false)} disabled={busy}>
                {pending === 'export' ? <LoaderCircle className="spin" /> : <ArrowDownToLine />} Скачать
              </button>
            </div>
          </div>
        </section>
      </div>}

      {screen === 'saved' && <section className="panel collection" aria-label="Определения отчётов">
        {saved.length === 0 ? <div className="empty"><FolderOpen size={25} />{busy ? 'Загрузка…' : 'Сохранённых отчётов пока нет.'}</div> :
          saved.map(item => <article key={item.id} className="collection-row">
            <span className="section-icon"><FileText /></span>
            <div><h2>{item.name}</h2><p>{item.title} · {dateFormat.format(new Date(item.updatedAt))}</p></div>
            <button className="button secondary" onClick={() => loadSaved(item.id)} disabled={busy}>Открыть <ArrowRight /></button>
          </article>)}
      </section>}

      {screen === 'jobs' && <section className="panel collection" aria-label="Список фоновых задач">
        {jobs.length === 0 ? <div className="empty"><Clock3 size={25} />Фоновых задач пока нет.</div> :
          jobs.map(item => {
            const status = jobStatuses[item.id];
            return <article className="collection-row" key={item.id}>
              <span className="section-icon"><FileText /></span>
              <div><h2>{item.title}</h2>
                <p>{item.format.toUpperCase()} · <span className={`job-status ${status?.status ?? ''}`}>
                  {status ? jobLabels[status.status] : 'Проверяем состояние…'}</span></p>
                {status?.error && <p className="job-error">{status.error}</p>}
              </div>
              {status?.fileUrl && <button className="button primary" disabled={busy}
                onClick={() => void perform('download-job', () => download(status.fileUrl!))}><ArrowDownToLine /> Скачать файл</button>}
            </article>;
          })}
      </section>}
    </main>
  </div>;
}
