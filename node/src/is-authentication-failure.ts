const sqlStates = new Set(['28P01', '28000']);
const mysqlAccessDenied = 1045;
const sqlServerLoginFailed = 18456;
const oracleInvalidLogin = 1017;

function isRejection(error: object): boolean {
  const fields = error as { code?: unknown; errno?: unknown; number?: unknown; errorNum?: unknown; message?: unknown };
  if (typeof fields.code === 'string' && (sqlStates.has(fields.code) || fields.code === 'ER_ACCESS_DENIED_ERROR')) {
    return true;
  }
  if (fields.errno === mysqlAccessDenied) return true;
  if (fields.number === sqlServerLoginFailed) return true;
  if (fields.errorNum === oracleInvalidLogin) return true;
  return typeof fields.message === 'string' && fields.message.startsWith('ORA-01017');
}

/**
 * True when `error`, or an error it wraps (`cause`, `AggregateError.errors`), says the database refused the user
 * name and password.
 *
 * Recognised: PostgreSQL SQLSTATE `28P01` and `28000` (pg, postgres.js), MySQL and MariaDB error `1045`
 * (mysql2, mariadb), SQL Server error `18456` (tedious, mssql) and Oracle `ORA-01017` (oracledb). Anything else, such
 * as a network failure or a missing database, gives false.
 *
 * @param error - The error a connect threw.
 * @returns True for a rejected login.
 */
export function isAuthenticationFailure(error: unknown): boolean {
  const seen = new Set<object>();
  const pending: unknown[] = [error];
  while (pending.length > 0 && seen.size < 16) {
    const current = pending.pop();
    if (typeof current !== 'object' || current === null || seen.has(current)) continue;
    seen.add(current);
    if (isRejection(current)) return true;
    const linked = current as { cause?: unknown; errors?: unknown };
    pending.push(linked.cause);
    if (Array.isArray(linked.errors)) pending.push(...(linked.errors as unknown[]));
  }
  return false;
}
