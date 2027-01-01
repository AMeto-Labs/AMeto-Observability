import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, map, throwError } from 'rxjs';

import { AiQueryDto, QueryField, QueryFieldsDto, QuerySourceName, QueryTableDto, SavedQueryDto } from '../models/query.model';
import { parseExactJson } from '../../shared/utils/exact-json';

/** The Query page's side of the API: running a query, the fields there are, the queries kept by name, those an AI saved. */
@Injectable({ providedIn: 'root' })
export class QueryService {
  private readonly http = inject(HttpClient);

  /**
   * Runs a query. Unsubscribing closes the request, and with it the scan on the server. An error is
   * the server's own sentence, which names the place of a mistake in the text.
   */
  run(q: string, from: string, to: string | undefined): Observable<QueryTableDto> {
    const params = new URLSearchParams({ q, from });
    if (to) params.set('to', to);
    // As text: a 64-bit id read by JSON.parse is another number.
    return this.http.get(`/api/query?${params.toString()}`, { responseType: 'text' }).pipe(
      map(body => parseExactJson(body) as QueryTableDto),
      catchError(e => throwError(() => new Error(reasonOf(e)))),
    );
  }

  fields(of: QuerySourceName): Observable<readonly QueryField[]> {
    return this.http.get<QueryFieldsDto>(`/api/query/fields?source=${of}`).pipe(map(found => found.fields.map(f => ({ ...f, of }))));
  }

  saved(): Observable<SavedQueryDto[]> {
    return this.http.get<SavedQueryDto[]>('/api/query/saved');
  }
  create(name: string, query: string): Observable<SavedQueryDto> {
    return this.http.post<SavedQueryDto>('/api/query/saved', { name, query }).pipe(catchError(e => throwError(() => new Error(reasonOf(e)))));
  }
  update(id: string, name: string, query: string): Observable<SavedQueryDto> {
    return this.http.put<SavedQueryDto>(`/api/query/saved/${encodeURIComponent(id)}`, { name, query })
      .pipe(catchError(e => throwError(() => new Error(reasonOf(e)))));
  }
  delete(id: string): Observable<void> {
    return this.http.delete<void>(`/api/query/saved/${encodeURIComponent(id)}`).pipe(catchError(e => throwError(() => new Error(reasonOf(e)))));
  }

  fromAi(): Observable<AiQueryDto[]> {
    return this.http.get<AiQueryDto[]>('/api/query/ai');
  }
  /** Takes it out of everybody's list; for an admin. */
  deleteFromAi(id: string): Observable<void> {
    return this.http.delete<void>(`/api/query/ai/${encodeURIComponent(id)}`).pipe(catchError(e => throwError(() => new Error(reasonOf(e)))));
  }
}

function reasonOf(e: unknown): string {
  if (!(e instanceof HttpErrorResponse)) return 'The query failed.';
  let body: unknown = e.error;
  if (typeof body === 'string') {
    try { body = JSON.parse(body); } catch { body = null; }
  }
  const said = (body as { error?: unknown } | null)?.error;
  if (typeof said === 'string' && said.trim()) return said.replace(/^Invalid query: /, '');
  if (e.status === 0)   return 'The server cannot be reached.';
  if (e.status === 414 || e.status === 431) return 'The query is too long to send.';
  return `The server answered ${e.status}.`;
}
