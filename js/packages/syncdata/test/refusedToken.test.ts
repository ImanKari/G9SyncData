/// <reference types="node" />
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { G9ReconnectPolicy, type G9ClientOptions } from '@g9tm/signalr-supernetcore-client';
import type { IRetryPolicy } from '@microsoft/signalr';
import { afterEach, describe, expect, it } from 'vitest';
import { G9SyncErrorCodes, G9SyncException } from '../src/abstractions/errors.js';
import { G9SignalRSyncTransport } from '../src/signalr/transport.js';

// 1.6.1 (LES-0116): a server that refuses the token at negotiate. SignalR keeps the status only in the text of its error, and the client's
// own loop tried again until the connect limit: a phone with a wrong clock said "weak link" for a minute and never asked for a new token.
// Against a real HTTP server, with the real clients. Twin of SignalRErrorPathTests.A_refused_credential_is_unauthorized_and_not_retried.

const servers: Server[] = [];
afterEach(() => {
  for (const s of servers.splice(0)) s.close();
});

async function answering(status: number) {
  const seen: (string | undefined)[] = [];
  const server = createServer((request, response) => {
    seen.push(request.headers.authorization);
    response.writeHead(status).end();
  });
  servers.push(server);
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return { seen, url: `http://127.0.0.1:${(server.address() as AddressInfo).port}/g9sync` };
}

const failure = async (p: Promise<void>): Promise<G9SyncException> => p.then(() => Promise.reject(new Error('expected a failure')), (e: G9SyncException) => e);
const quiet = { logLevel: 'none' } as Partial<G9ClientOptions>;

describe('a token refused at negotiate', () => {
  it.each([401, 403])('%i is Unauthorized at once for every caller, and the next connect asks for a new token', async (status) => {
    const { seen, url } = await answering(status);
    let token = 0;
    const transport = new G9SignalRSyncTransport({ url, connectTimeoutMs: 20000, accessTokenFactory: () => `t${++token}`, client: quiet });
    const started = Date.now();
    const errors = await Promise.all([failure(transport.connect()), failure(transport.connect())]);
    expect(Date.now() - started).toBeLessThan(5000);
    for (const error of errors) expect([error.code, error.retryable, error.timedOut]).toEqual([G9SyncErrorCodes.Unauthorized, false, false]);
    const asked = seen.length;
    expect(asked).toBeLessThanOrEqual(2); // SignalR itself asks the factory once more on a 401

    await new Promise((resolve) => setTimeout(resolve, 1500));
    expect(seen.length).toBe(asked); // nothing goes on in the background
    expect((await failure(transport.connect())).code).toBe(G9SyncErrorCodes.Unauthorized);
    expect(seen[asked]).not.toBe(seen[0]);
    await transport.dispose();
  });

  it('another status is still a server to wait for', async () => {
    const { seen, url } = await answering(503);
    const transport = new G9SignalRSyncTransport({ url, connectTimeoutMs: 2500, client: quiet });
    const error = await failure(transport.connect());
    expect([error.code, error.retryable, error.timedOut]).toEqual([G9SyncErrorCodes.NetworkFailure, true, true]);
    expect(seen.length).toBeGreaterThan(1);
    await transport.dispose();
  });

  it('keeps the host’s reconnect policy for everything else', () => {
    const policyOf = (reconnectPolicy?: G9ClientOptions['reconnectPolicy']): IRetryPolicy => {
      let built: G9ClientOptions | null = null;
      new G9SignalRSyncTransport({
        url: 'https://sync.example/g9sync',
        client: reconnectPolicy === undefined ? {} : { reconnectPolicy },
        createClient: (options) => ((built = options), { connection: {}, on: () => undefined }) as never,
      });
      return built!.reconnectPolicy as IRetryPolicy;
    };
    const next = (policy: IRetryPolicy, message: string, attempt = 3) => policy.nextRetryDelayInMilliseconds({ previousRetryCount: attempt, elapsedMilliseconds: 0, retryReason: new Error(message) });
    const refused = "Failed to complete negotiation with the server: Error: Unauthorized: Status code '401'";
    for (const given of [undefined, { delaysMs: [7], maxDelayMs: 7, jitter: 0 }, new G9ReconnectPolicy({ delaysMs: [7], maxDelayMs: 7, jitter: 0 }), { nextRetryDelayInMilliseconds: () => 7 }]) {
      const policy = policyOf(given);
      expect(next(policy, refused)).toBeNull();
      const delay = next(policy, "Failed to complete negotiation with the server: Error: Status code '503'");
      if (given === undefined) expect(delay).toBeGreaterThan(1000);
      else expect(delay).toBe(7);
      expect(next(policy, "a row said Status code '401'")).not.toBeNull();
    }
  });
});
