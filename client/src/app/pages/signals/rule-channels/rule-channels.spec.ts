import { TestBed } from '@angular/core/testing';
import { Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, afterEach } from 'vitest';

import { RuleChannelsComponent } from './rule-channels';
import { ChannelDraft, SECRET_MASK, newChannel } from '../rule-draft';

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
