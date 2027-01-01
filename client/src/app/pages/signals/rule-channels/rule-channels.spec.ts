import { TestBed } from '@angular/core/testing';
import { Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, afterEach } from 'vitest';

import { RuleChannelsComponent } from './rule-channels';
import { ChannelDraft, SECRET_MASK, newChannel, unreadableIn } from '../rule-draft';

@Component({
  imports: [RuleChannelsComponent],
  template: `<app-rule-channels [(channels)]="channels" />`,
})
class Host {
  readonly channels = signal<ChannelDraft[]>([]);
}

/**
 * The channels of a rule as the editor shows them: added and removed, each removal leaving the
 * others their place in the stored rule; and a stored secret, which comes back hidden, cleared when
 * the name it is kept by changes — kept under a new name it would be sent as the mask itself.
 */
describe('the rule\'s channels', () => {
  afterEach(() => TestBed.resetTestingModule());

  function setup(channels: ChannelDraft[]) {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(Host);
    fixture.componentInstance.channels.set(channels);
    fixture.detectChanges();
    return { fixture, host: fixture.componentInstance, el: fixture.nativeElement as HTMLElement };
  }

  function stored(type: ChannelDraft['type'], ref: number, patch: Partial<ChannelDraft> = {}): ChannelDraft {
    return { ...newChannel(type), ref, ...patch };
  }

  function edit(input: HTMLInputElement, value: string): void {
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  it('adds a channel of the kind asked, and removes one, the others keeping their place in the stored rule', () => {
    const { fixture, host, el } = setup([stored('slack', 0), stored('telegram', 1)]);
    [...el.querySelectorAll<HTMLButtonElement>('button')].find(b => b.textContent?.trim() === '+ Webhook')!.click();
    fixture.detectChanges();
    expect(host.channels().map(c => [c.type, c.ref])).toEqual([['slack', 0], ['telegram', 1], ['webhook', null]]);

    el.querySelector<HTMLButtonElement>('[aria-label="Remove channel"]')!.click();
    fixture.detectChanges();
    expect(host.channels().map(c => [c.type, c.ref])).toEqual([['telegram', 1], ['webhook', null]]);
  });

  it('says of each channel which secrets cannot be read, until they are typed again or taken out', async () => {
    const { fixture, el } = setup([
      stored('telegram', 0, { botToken: SECRET_MASK, chatId: '42', unreadable: ['botToken'] }),
      stored('webhook', 1, { headers: [{ key: 'Authorization', value: SECRET_MASK }, { key: 'X-Team', value: SECRET_MASK }, { key: 'X-Fine', value: SECRET_MASK }], unreadable: ['Authorization', 'X-Team'] }),
      stored('slack', 2, { webhookUrl: SECRET_MASK }),
    ]);
    await fixture.whenStable();
    const said = () => [...el.querySelectorAll('.ch-card')].map(c => c.querySelector('.ch-unreadable')?.textContent?.replace(/\s+/g, ' ').trim() ?? null);
    expect(said()).toEqual([
      'Nothing is sent to this channel: the bot token cannot be read. It was encrypted with another master key, or is damaged. Start the server with the old key, or type it again here.',
      'Nothing is sent to this channel: the header Authorization and the header X-Team cannot be read. They were encrypted with another master key, or are damaged. Start the server with the old key, or type them again here.',
      null,
    ]);

    edit(el.querySelector<HTMLInputElement>('[aria-label="Bot token"]')!, 'typed');
    el.querySelectorAll<HTMLButtonElement>('[aria-label="Remove header"]')[0].click();
    fixture.detectChanges();
    expect(said()).toEqual([null, expect.stringContaining('channel: the header X-Team cannot be read.'), null]);

    edit(el.querySelectorAll<HTMLInputElement>('[aria-label="Header value"]')[0], 'typed');
    fixture.detectChanges();
    expect(said()).toEqual([null, null, null]);
  });

  it('names the secret of every kind of channel that cannot be read', () => {
    const kinds: [ChannelDraft['type'], Partial<ChannelDraft>][] = [
      ['slack', { webhookUrl: SECRET_MASK, unreadable: ['webhookUrl'] }], ['discord', { webhookUrl: SECRET_MASK, unreadable: ['webhookUrl'] }],
      ['teams', { webhookUrl: SECRET_MASK, unreadable: ['webhookUrl'] }], ['pagerduty', { routingKey: SECRET_MASK, unreadable: ['routingKey'] }],
      ['httpflow', { secrets: [{ name: 'TOKEN', value: SECRET_MASK }, { name: 'TYPED', value: 'typed' }], unreadable: ['TOKEN', 'TYPED'] }],
      ['smtp', { username: 'u', password: SECRET_MASK, unreadable: ['password'] }],
    ];
    expect(kinds.map(([type, patch], i) => unreadableIn(stored(type, i, patch)))).toEqual(
      [['the webhook URL'], ['the webhook URL'], ['the webhook URL'], ['the routing key'], ['the secret TOKEN'], ['the password']]);
    // A mail server that is given no user name is not given the password.
    expect(unreadableIn(stored('smtp', 0, { password: SECRET_MASK, unreadable: ['password'] }))).toEqual([]);
  });

  it('clears a hidden header value when the header is renamed, and keeps it while the name stays', async () => {
    const { fixture, host, el } = setup([stored('webhook', 0, { url: 'https://hooks.example/x', headers: [{ key: 'Authorisation', value: SECRET_MASK }] })]);
    await fixture.whenStable();
    const name = el.querySelector<HTMLInputElement>('[aria-label="Header name"]')!;

    edit(name, 'Authorisation');   // the same name: nothing to clear
    expect(host.channels()[0].headers[0]).toEqual({ key: 'Authorisation', value: SECRET_MASK });

    edit(name, 'Authorization');
    fixture.detectChanges();
    expect(host.channels()[0].headers[0]).toEqual({ key: 'Authorization', value: '' });
  });

  it('clears a hidden secret of an HTTP flow when the secret is renamed', async () => {
    const { fixture, host, el } = setup([stored('httpflow', 0, { secrets: [{ name: 'TOKEN', value: SECRET_MASK }, { name: 'PLAIN', value: 'typed' }] })]);
    await fixture.whenStable();
    const names = el.querySelectorAll<HTMLInputElement>('[aria-label="Secret name"]');

    edit(names[0], 'TOKEN2');
    edit(names[1], 'PLAIN2');   // a value typed here is the user's own: renaming keeps it
    fixture.detectChanges();
    expect(host.channels()[0].secrets).toEqual([{ name: 'TOKEN2', value: '' }, { name: 'PLAIN2', value: 'typed' }]);
  });
});
