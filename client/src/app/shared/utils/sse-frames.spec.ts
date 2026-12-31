import { SseFrameReader } from './sse-frames';

describe('SseFrameReader', () => {
  const text = 'data: {"a":"x y"}\n\n: keepalive\n\ndata: 1\ndata: 2\n\nevent: done\ndata: {}\n\n';
  const frames = [
    { event: 'message', data: '{"a":"x y"}' },
    { event: 'message', data: '1\n2' },
    { event: 'done', data: '{}' },
  ];

  it('reads the same frames wherever the text is cut, each once', () => {
    for (let cut = 0; cut <= text.length; cut++) {
      const reader = new SseFrameReader();
      expect([...reader.read(text.slice(0, cut)), ...reader.read(text)], `cut at ${cut}`).toEqual(frames);
      expect(reader.read(text)).toEqual([]);
    }
  });

  it('keeps a frame that has not ended to itself', () => {
    const reader = new SseFrameReader();
    expect(reader.read('data: 1\n')).toEqual([]);
    expect(reader.read('data: 1\n\ndata: 2')).toEqual([{ event: 'message', data: '1' }]);
  });
});
