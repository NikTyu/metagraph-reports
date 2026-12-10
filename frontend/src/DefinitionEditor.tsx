import type { ReactNode } from 'react';
import { ArrowDown, ArrowUp, ChevronDown, Database, ListFilter, Plus, SlidersHorizontal, X } from 'lucide-react';
import type { Aggregate, Definition, FieldSample, Source, SourceKind, Template } from './contracts';

const aggregateNames: Record<Aggregate, string> = {
  count: 'Количество', sum: 'Сумма', min: 'Минимум', max: 'Максимум', avg: 'Среднее',
};

interface EditorProps {
  definition: Definition;
  templates: Template[];
  parameters: string;
  fields: FieldSample[];
  pending: string | null;
  onTemplate: (id: string) => void;
  onChange: (definition: Definition) => void;
  onParameters: (parameters: string) => void;
  onDiscover: () => void;
}

function Field({ label, children }: { label: string; children: ReactNode }) {
  return <label className="field"><span>{label}</span>{children}</label>;
}

function Section({ title, icon, children }: { title: string; icon: ReactNode; children: ReactNode }) {
  return <section className="editor-section">
    <div className="section-title"><span className="section-icon">{icon}</span><h2>{title}</h2></div>
    {children}
  </section>;
}

export function toLocalInput(date: string | null) {
  if (!date) return '';
  const time = new Date(date);
  return new Date(time.getTime() - time.getTimezoneOffset() * 60_000).toISOString().slice(0, 19);
}

export function DefinitionEditor(props: EditorProps) {
  const { definition: report, templates, parameters, fields, onChange, onParameters } = props;
  const source = report.source;
  const updateSource = (patch: Partial<Source>) => onChange({ ...report, source: { ...source, ...patch } });
  const update = (patch: Partial<Definition>) => onChange({ ...report, ...patch });

  function changeKind(kind: SourceKind) {
    onParameters('');
    updateSource({
      kind, parameters: null, elementType: kind === 'structured' ? source.elementType || 'Task' : null,
      elementId: kind === 'subgraph' ? source.elementId || '' : null,
    });
  }

  function moveColumn(index: number, offset: number) {
    const columns = [...report.columns];
    [columns[index], columns[index + offset]] = [columns[index + offset], columns[index]];
    update({ columns });
  }

  return <div className="editor">
    <datalist id="fields">
      {fields.map(item => <option key={item.field} value={item.field}>{item.example}</option>)}
    </datalist>

    <Section title="Источник данных" icon={<Database />}>
      <Field label="Шаблон отчёта">
        <select value={report.templateId} onChange={event => props.onTemplate(event.target.value)}>
          {templates.map(template => <option key={template.id} value={template.id}>{template.name}</option>)}
        </select>
      </Field>
      <p className="field-hint">{templates.find(item => item.id === report.templateId)?.description}</p>
      <div className="field-grid">
        <Field label="Тип запроса">
          <select value={source.kind} onChange={event => changeKind(event.target.value as SourceKind)}>
            <option value="structured">Структурированный</option>
            <option value="slice">Многомерный срез</option>
            <option value="subgraph">Подграф элемента</option>
          </select>
        </Field>
        <Field label="Ревизия">
          <input value={report.revision ?? ''} inputMode="numeric" placeholder="Текущая" maxLength={20}
            onChange={event => update({ revision: event.target.value })} />
        </Field>
      </div>
      {source.kind === 'structured' &&
        <Field label="Тип элемента">
          <input value={source.elementType ?? ''} placeholder="Task" maxLength={120}
            onChange={event => updateSource({ elementType: event.target.value })} />
        </Field>}
      {source.kind === 'subgraph' && <>
        <div className="field-grid">
          <Field label="ID элемента">
            <input value={source.elementId ?? ''} placeholder="Atom#500" maxLength={120}
              onChange={event => updateSource({ elementId: event.target.value })} />
          </Field>
          <Field label="Глубина">
            <input type="number" min={1} max={10} value={source.maxDepth || ''}
              onChange={event => updateSource({ maxDepth: Number(event.target.value) })} />
          </Field>
        </div>
        <div className="checks">
          <label><input type="checkbox" checked={source.followContainment}
            onChange={event => updateSource({ followContainment: event.target.checked })} /> Вложенность</label>
          <label><input type="checkbox" checked={source.followEdges}
            onChange={event => updateSource({ followEdges: event.target.checked })} /> Связи</label>
        </div>
      </>}
      {source.kind !== 'subgraph' &&
        <details className="rules" open={source.kind === 'slice' || undefined}>
          <summary><ChevronDown size={16} /> Параметры запроса</summary>
          <Field label="Параметры Metagraph (JSON)">
            <textarea spellCheck={false} rows={source.kind === 'slice' ? 7 : 4} maxLength={32000} value={parameters}
              placeholder={source.kind === 'slice' ? '{"mustContainPairs": []}' : '{"filters": [], "traversals": []}'}
              onChange={event => onParameters(event.target.value)} />
          </Field>
        </details>}
    </Section>

    <Section title="Структура отчёта" icon={<ListFilter />}>
      <div className="structure-head">
        <span>Колонки</span>
        <button type="button" className="text-button" onClick={props.onDiscover} disabled={props.pending !== null}>
          {props.pending === 'fields' ? 'Загрузка…' : 'Найти поля'}
        </button>
      </div>
      {fields.length > 0 && <div className="field-pills" aria-label="Найденные поля">
        {fields.map(item => <button type="button" className="field-pill" key={item.field} title={item.example}
          disabled={report.columns.length >= 16 || report.columns.some(column => column.field === item.field)}
          onClick={() => update({ columns: [...report.columns, { field: item.field, header: item.field }] })}>
          <Plus size={12} /> {item.field}
        </button>)}
      </div>}
      <div className="columns-caption"><span>Поле</span><span>Заголовок</span></div>
      <div className="rule-list">
        {report.columns.map((column, index) => <div className="column-row" key={index}>
          <input aria-label={`Поле колонки ${index + 1}`} list="fields" value={column.field} maxLength={180}
            onChange={event => update({ columns: report.columns.map((item, i) =>
              i === index ? { ...item, field: event.target.value } : item) })} />
          <input aria-label={`Название колонки ${index + 1}`} value={column.header} maxLength={100}
            onChange={event => update({ columns: report.columns.map((item, i) =>
              i === index ? { ...item, header: event.target.value } : item) })} />
          <div className="row-actions">
            <button type="button" title="Переместить выше" aria-label="Переместить выше" disabled={index === 0}
              onClick={() => moveColumn(index, -1)}><ArrowUp size={14} /></button>
            <button type="button" title="Переместить ниже" aria-label="Переместить ниже" disabled={index === report.columns.length - 1}
              onClick={() => moveColumn(index, 1)}><ArrowDown size={14} /></button>
            <button type="button" title="Удалить колонку" aria-label={`Удалить колонку ${index + 1}`}
              onClick={() => update({ columns: report.columns.filter((_, i) => i !== index) })}><X size={15} /></button>
          </div>
        </div>)}
      </div>
      <button type="button" className="text-button add-button" disabled={report.columns.length >= 16}
        onClick={() => update({ columns: [...report.columns, { field: '', header: '' }] })}><Plus size={15} /> Добавить колонку</button>
      <details className="rules">
        <summary><ChevronDown size={16} /> Сортировка и группировка</summary>
        <div className="rule-list">
          {report.orderBy.map((rule, index) => <div className="rule-row" key={index}>
            <input aria-label={`Поле сортировки ${index + 1}`} list="fields" value={rule.field} placeholder="Поле"
              onChange={event => update({ orderBy: report.orderBy.map((item, i) =>
                i === index ? { ...item, field: event.target.value } : item) })} />
            <select aria-label={`Направление сортировки ${index + 1}`} value={rule.direction}
              onChange={event => update({ orderBy: report.orderBy.map((item, i) =>
                i === index ? { ...item, direction: event.target.value as 'asc' | 'desc' } : item) })}>
              <option value="asc">По возрастанию</option><option value="desc">По убыванию</option>
            </select>
            <button className="icon-button" type="button" aria-label={`Удалить сортировку ${index + 1}`}
              onClick={() => update({ orderBy: report.orderBy.filter((_, i) => i !== index) })}><X size={15} /></button>
          </div>)}
          <button type="button" className="text-button add-button" disabled={report.orderBy.length >= 8}
            onClick={() => update({ orderBy: [...report.orderBy, { field: '', direction: 'asc' }] })}>
            <Plus size={15} /> Добавить сортировку
          </button>
          {report.groupBy.map((field, index) => <div className="rule-row single" key={index}>
            <input aria-label={`Поле группировки ${index + 1}`} list="fields" value={field} placeholder="Поле группировки"
              onChange={event => update({ groupBy: report.groupBy.map((item, i) => i === index ? event.target.value : item) })} />
            <button className="icon-button" type="button" aria-label={`Удалить группировку ${index + 1}`}
              onClick={() => update({ groupBy: report.groupBy.filter((_, i) => i !== index) })}><X size={15} /></button>
          </div>)}
          <button type="button" className="text-button add-button" disabled={report.groupBy.length >= 5}
            onClick={() => update({ groupBy: [...report.groupBy, ''] })}><Plus size={15} /> Добавить группировку</button>
        </div>
      </details>
      <details className="rules">
        <summary><ChevronDown size={16} /> Агрегаты {report.aggregates.length > 0 && <span className="rule-count">{report.aggregates.length}</span>}</summary>
        <div className="rule-list">
          {report.aggregates.map((item, index) => {
            const change = (patch: Partial<Definition['aggregates'][number]>) =>
              update({ aggregates: report.aggregates.map((current, i) => i === index ? { ...current, ...patch } : current) });
            return <div className="aggregate-row" key={index}>
              <select aria-label={`Функция агрегата ${index + 1}`} value={item.function}
                onChange={event => change({ function: event.target.value as Aggregate })}>
                {Object.entries(aggregateNames).map(([value, name]) => <option key={value} value={value}>{name}</option>)}
              </select>
              <input aria-label={`Поле агрегата ${index + 1}`} list="fields" value={item.field ?? ''}
                placeholder={item.function === 'count' ? 'Все строки' : 'Поле'}
                onChange={event => change({ field: event.target.value || null })} />
              <button type="button" className="icon-button" aria-label={`Удалить агрегат ${index + 1}`}
                onClick={() => update({ aggregates: report.aggregates.filter((_, i) => i !== index) })}><X size={15} /></button>
              <input className="aggregate-label" aria-label={`Название агрегата ${index + 1}`} value={item.label}
                placeholder="Название агрегата" onChange={event => change({ label: event.target.value })} />
            </div>;
          })}
          <button type="button" className="text-button add-button" disabled={report.aggregates.length >= 12}
            onClick={() => update({ aggregates: [...report.aggregates, { function: 'count', field: null, label: '' }] })}>
            <Plus size={15} /> Добавить агрегат
          </button>
        </div>
      </details>
    </Section>

    <Section title="Оформление" icon={<SlidersHorizontal />}>
      <Field label="Название определения">
        <input value={report.name} maxLength={120} onChange={event => update({ name: event.target.value })} />
      </Field>
      <Field label="Заголовок документа">
        <input value={report.title} maxLength={240} onChange={event => update({ title: event.target.value })} />
      </Field>
      <Field label="Автор">
        <input value={report.author ?? ''} maxLength={120} placeholder="Имя автора"
          onChange={event => update({ author: event.target.value })} />
      </Field>
      <Field label="Дата и время (по умолчанию — при запуске)">
        <input type="datetime-local" step="1" value={toLocalInput(report.generatedAt)}
          onChange={event => update({ generatedAt: event.target.value ? new Date(event.target.value).toISOString() : null })} />
      </Field>
    </Section>
  </div>;
}
