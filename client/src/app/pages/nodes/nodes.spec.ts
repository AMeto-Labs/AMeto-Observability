import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { importProvidersFrom } from '@angular/core';
import { LucideAngularModule, Network } from 'lucide-angular';
import { NodeDto } from '../../core/models/node.model';
import { NodesComponent } from './nodes';

const URL = '/api/replication/nodes';
const WITHOUT_A_CLUSTER = 'runs without a cluster';
const ON_ITS_OWN = 'this server is on its own';
const NOT_READ = 'could not be read';

const local: NodeDto = { id: 0, address: 'http://node0:5341', lastSeenUtc: '2027-01-01T10:00:00Z', healthy: true, local: true };
const peer: NodeDto = { id: 1, address: 'http://node1:5341', lastSeenUtc: '2027-01-01T09:59:58Z', healthy: true, local: false };

describe('NodesComponent', () => {
  let fixture: ComponentFixture<NodesComponent>;
  let http: HttpTestingController;

  const text = () => (fixture.nativeElement.textContent as string).replace(/\s+/g, ' ');
  const cards = () => [...fixture.nativeElement.querySelectorAll('.node-card')] as HTMLElement[];

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        importProvidersFrom(LucideAngularModule.pick({ Network })),
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(NodesComponent);
    fixture.detectChanges();
  });

  afterEach(() => http.verify());

  function answer(nodes: NodeDto[]): void {
    http.expectOne(URL).flush(nodes);
    fixture.detectChanges();
  }

  it('lists the nodes, and says which of them is this server and which does not answer', () => {
    answer([local, peer, { ...peer, id: 2, address: 'http://node2:5341', healthy: false }]);

    const [first, second, third] = cards().map(c => c.textContent!.replace(/\s+/g, ' '));
    expect(first).toContain('http://node0:5341');
    expect(first).toContain('Node 0 · this server');
    expect(first).not.toContain('last seen');
    expect(second).toContain('http://node1:5341');
    expect(second).toMatch(/Node 1 · healthy · last seen \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}/);
    expect(third).toContain('Node 2 · not answering · last seen');

    expect(cards().map(c => !!c.querySelector('.status-dot.healthy'))).toEqual([true, true, false]);
    for (const other of [WITHOUT_A_CLUSTER, ON_ITS_OWN, NOT_READ]) expect(text()).not.toContain(other);
  });

  it('says that a node has no address', () => {
    answer([{ ...local, address: '' }]);

    expect(cards()[0].querySelector('.node-addr')!.textContent).toBe('Address not set');
  });

  it('says that no other node has been heard from, beside this one', () => {
    answer([local]);

    expect(cards().length).toBe(1);
    expect(text()).toContain(ON_ITS_OWN);
    expect(text()).not.toContain(WITHOUT_A_CLUSTER);
  });

  it('says that the server runs without a cluster', () => {
    answer([]);

    expect(text()).toContain(WITHOUT_A_CLUSTER);
    expect(text()).not.toContain(ON_ITS_OWN);
    expect(text()).not.toContain(NOT_READ);
  });

  it('says that the list could not be read, and reads it again when asked', () => {
    expect(text()).toContain('Loading');
    http.expectOne(URL).flush(null, { status: 503, statusText: 'Service Unavailable' });
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[role=alert]').textContent).toContain(NOT_READ);
    expect(text()).not.toContain(WITHOUT_A_CLUSTER);

    fixture.nativeElement.querySelector('[role=alert] button').click();
    answer([local, peer]);

    expect(cards().length).toBe(2);
    expect(text()).not.toContain(NOT_READ);
  });
});
