import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

const execFileAsync = promisify(execFile);

export interface KombajnMailAttachment {
  filename: string;
  contentType: string;
  size: number;
  sha256: string;
  content: string;
}

export interface KombajnMailMessage {
  id: string;
  transport: string;
  from: string;
  to: string[];
  size: number;
  at: string;
  subject: string;
  headerFrom: string;
  headerTo: string;
  replyTo: string;
  text: string;
  attachments: KombajnMailAttachment[];
}

export interface KombajnMailSinkResponse {
  count: number;
  messages: KombajnMailMessage[];
}

/**
 * Odczytuje wiadomości z odbiornika poczty przebiegu Kombajnu (`[instance] mail = "sink"`, `[suites.e2e] mail = "read"`).
 */
export async function fetchMailSinkMessages(): Promise<KombajnMailSinkResponse> {
  const mailUrl = process.env.KOMBAJN_MAIL_URL;
  if (!mailUrl) {
    throw new Error('Brak KOMBAJN_MAIL_URL — zestaw wymaga `mail = "read"` w kombajn.toml.');
  }

  const endpoint = `${mailUrl.replace(/\/+$/, '')}/messages`;
  const resp = await fetch(endpoint);
  if (!resp.ok) {
    throw new Error(`GET ${endpoint} zwróciło status ${resp.status}`);
  }
  return (await resp.json()) as KombajnMailSinkResponse;
}

function buildOracleEnv(): NodeJS.ProcessEnv {
  const host = process.env.KOMBAJN_ORACLE_PGHOST;
  const port = process.env.KOMBAJN_ORACLE_PGPORT;
  const database = process.env.KOMBAJN_ORACLE_PGDATABASE;
  const user = process.env.KOMBAJN_ORACLE_PGUSER;
  const password = process.env.KOMBAJN_ORACLE_PGPASSWORD;
  if (!host || !port || !database || !user || !password) {
    throw new Error('Brak zmiennych KOMBAJN_ORACLE_* — zestaw wymaga `database = "read"` w kombajn.toml.');
  }

  return {
    ...process.env,
    PGHOST: host,
    PGPORT: port,
    PGDATABASE: database,
    PGUSER: user,
    PGPASSWORD: password,
    PGAPPNAME: process.env.KOMBAJN_ORACLE_PGAPPNAME ?? 'sportrental-e2e-oracle',
  };
}

/**
 * Wykonuje zapytanie tylko do odczytu na klonie PostgreSQL rolą `<klon>_ro` (`KOMBAJN_ORACLE_*`) i zwraca pierwszą wartość.
 */
export async function queryOracleScalar(sql: string): Promise<string> {
  const env = buildOracleEnv();
  const psqlBin = process.platform === 'win32' ? 'psql' : '/usr/bin/psql';
  const { stdout } = await execFileAsync(
    psqlBin,
    ['-X', '-q', '-t', '-A', '-v', 'ON_ERROR_STOP=1', '-c', sql],
    { env, timeout: 15_000 },
  );
  return stdout.trim();
}

/**
 * Wykonuje zapytanie JSON (`SELECT coalesce(json_agg(t), '[]'::json) FROM (...) t`) rolą `<klon>_ro`.
 */
export async function queryOracleJson<T>(innerSelectSql: string): Promise<T[]> {
  const wrapped = `SELECT coalesce(json_agg(row_to_json(t)), '[]'::json)::text FROM (${innerSelectSql}) t`;
  const raw = await queryOracleScalar(wrapped);
  return JSON.parse(raw || '[]') as T[];
}

/**
 * Próbuje wykonać instrukcję zapisu rolą `<klon>_ro` — używane do weryfikacji, że wyrocznia odrzuca modyfikacje.
 */
export async function tryExecOracleWrite(sql: string): Promise<{ ok: boolean; error: string }> {
  const env = buildOracleEnv();
  const psqlBin = process.platform === 'win32' ? 'psql' : '/usr/bin/psql';
  try {
    await execFileAsync(
      psqlBin,
      ['-X', '-q', '-t', '-A', '-v', 'ON_ERROR_STOP=1', '-c', sql],
      { env, timeout: 15_000 },
    );
    return { ok: true, error: '' };
  } catch (err: unknown) {
    const stderr = (err as { stderr?: string; message?: string })?.stderr ?? String(err);
    return { ok: false, error: stderr };
  }
}
