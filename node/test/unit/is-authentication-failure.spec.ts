import { describe, expect, it } from 'vitest';
import { isAuthenticationFailure } from '../../src/public-api.ts';

describe('isAuthenticationFailure', () => {
  it.each([
    ['PostgreSQL 28P01', Object.assign(new Error('password authentication failed'), { code: '28P01' })],
    ['PostgreSQL 28000', Object.assign(new Error('no pg_hba.conf entry'), { code: '28000' })],
    ['MySQL 1045', Object.assign(new Error('Access denied'), { errno: 1045, code: 'ER_ACCESS_DENIED_ERROR' })],
    ['SQL Server 18456', Object.assign(new Error('Login failed'), { number: 18456 })],
    ['Oracle ORA-01017', Object.assign(new Error('ORA-01017: invalid credential'), { errorNum: 1017 })],
    ['a wrapped cause', new Error('connect failed', { cause: Object.assign(new Error('x'), { code: '28P01' }) })],
    ['an AggregateError', new AggregateError([new Error('a'), Object.assign(new Error('b'), { errno: 1045 })])],
  ])('recognises %s', (_name, error) => {
    expect(isAuthenticationFailure(error)).toBe(true);
  });

  it.each([
    ['a network failure', Object.assign(new Error('connect ECONNREFUSED'), { code: 'ECONNREFUSED' })],
    ['a missing database', Object.assign(new Error('database "x" does not exist'), { code: '3D000' })],
    ['a string', 'nope'],
    ['undefined', undefined],
  ])('ignores %s', (_name, error) => {
    expect(isAuthenticationFailure(error)).toBe(false);
  });
});
