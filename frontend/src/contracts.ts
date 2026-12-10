export type SourceKind = 'structured' | 'slice' | 'subgraph';
export type Format = 'html' | 'pdf' | 'csv';
export type Aggregate = 'count' | 'sum' | 'min' | 'max' | 'avg';

export interface Source {
  kind: SourceKind;
  elementType?: string | null;
  parameters?: Record<string, unknown> | null;
  elementId?: string | null;
  maxDepth: number;
  followContainment: boolean;
  followEdges: boolean;
}

export interface Definition {
  name: string;
  title: string;
  author: string | null;
  generatedAt: string | null;
  templateId: string;
  source: Source;
  columns: { field: string; header: string }[];
  orderBy: { field: string; direction: 'asc' | 'desc' }[];
  groupBy: string[];
  aggregates: { function: Aggregate; field: string | null; label: string }[];
  revision?: string | null;
}

export interface Template {
  id: string;
  name: string;
  description: string;
  style: string;
  definition: Definition;
}

export interface Preview {
  html: string;
  rowCount: number;
  truncated: boolean;
  revision: string;
  generatedAt: string;
}

export interface FieldSample { field: string; example: string }
export interface FieldResult { fields: FieldSample[]; revision: string }
export interface Saved { id: string; definition: Definition; updatedAt: string }
export interface SavedSummary { id: string; name: string; title: string; templateId: string; updatedAt: string }
export interface Job { id: string; status: 'queued' | 'processing' | 'ready' | 'failed'; fileUrl?: string; error?: string }
export interface JobEntry { id: string; title: string; format: Format }

export async function api<T>(path: string, method = 'GET', body?: unknown, signal?: AbortSignal): Promise<T> {
  const response = await request(path, method, body, signal);
  return response.json();
}

export async function download(path: string, body?: unknown) {
  const response = await request(path, body === undefined ? 'GET' : 'POST', body);
  const objectUrl = URL.createObjectURL(await response.blob());
  const link = document.createElement('a');
  link.href = objectUrl;
  link.download = response.headers.get('content-disposition')?.match(/filename="?([^";]+)"?/i)?.[1] ?? 'report';
  document.body.append(link);
  link.click();
  link.remove();
  window.setTimeout(() => URL.revokeObjectURL(objectUrl), 1000);
}

async function request(path: string, method: string, body?: unknown, signal?: AbortSignal) {
  let response: Response;
  try {
    response = await fetch(path, {
      method, signal,
      headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch (error) {
    if (signal?.aborted) throw error;
    throw new Error('Не удалось связаться с модулем отчётов.');
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => null);
    throw new Error(problem?.detail || `Запрос завершился ошибкой (${response.status}).`);
  }
  return response;
}
