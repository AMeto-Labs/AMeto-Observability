/** One frame of an event stream: its name (`message` when it has none) and its data. */
export interface SseFrame { event: string; data: string }

/**
 * Reads the frames out of an event stream that arrives as one growing text, the way a request
 * reports its progress. Each call is given all of the text so far and answers with the frames that
 * have ended since the call before; the start of the next one waits for its end.
 *
 * Comments (keepalives) are not frames. Lines end with `\n`, as this server writes them.
 */
export class SseFrameReader {
  private at = 0;

  read(text: string): SseFrame[] {
    const frames: SseFrame[] = [];
    for (let end: number; (end = text.indexOf('\n\n', this.at)) >= 0; this.at = end + 2) {
      let event = 'message';
      const data: string[] = [];
      for (const line of text.slice(this.at, end).split('\n')) {
        if (line.startsWith('event:')) event = line.slice(6).trimStart();
        else if (line.startsWith('data:')) data.push(line.slice(line[5] === ' ' ? 6 : 5));
      }
      if (data.length > 0) frames.push({ event, data: data.join('\n') });
    }
    return frames;
  }
}
