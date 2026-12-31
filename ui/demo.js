// Simulated people and sensors, used only when no desktop host is present.
if (!nostromo.hosted) {
  const person = name => ({ id: name, name });
  const general = { id: 'general', name: 'General', members: ['Alex', 'Sam', 'Jordan'].map(person) };
  const gaming = { id: 'gaming', name: 'Gaming', members: ['Riley', 'Casey'].map(person) };
  gaming.members[1].muted = true;

  // value, step, low, high
  const model = {
    cpuTemp: [62, 7, 45, 93], cpuLoad: [24, 20, 3, 100], cpuClock: [4.9, .4, 3.6, 5.5], cpuPower: [88, 24, 35, 160],
    gpuTemp: [58, 5, 38, 84], gpuLoad: [35, 24, 0, 100], gpuClock: [2.3, .3, .6, 2.9], gpuPower: [210, 60, 40, 575],
    memory: [47, 2, 30, 80], vram: [31, 4, 8, 90], diskLoad: [6, 14, 0, 100], diskTemp: [44, 2, 35, 62],
    netDown: [12, 20, 0, 125], netUp: [2, 4, 0, 40],
  };
  const step = () => {
    const values = {};
    for (const [id, m] of Object.entries(model)) {
      m[0] = Math.min(m[3], Math.max(m[2], m[0] + (Math.random() - .5) * m[1]));
      values[id] = m[0];
    }
    values.uptime = 93784 + performance.now() / 1000;
    nostromo.apply({ type: 'sensors', values });
  };
  const lounge = { id: 'lounge', name: 'Lounge', members: [] };
  const pushVoice = () => nostromo.apply({ type: 'voice', channels: structuredClone([general, gaming, lounge]) });

  nostromo.apply({ type: 'log', text: 'Running on simulated data' });
  nostromo.apply({ type: 'link', text: 'Simulated' });
  nostromo.apply({ type: 'hardware', names: { cpu: 'Example CPU 12-Core', gpu: 'Example GPU 32 GB' } });
  for (let i = 0; i < 90; i++) step();
  pushVoice();
  setInterval(step, 1000);
  setInterval(() => {
    const present = general.members.some(m => m.id === 'Morgan');
    general.members = present ? general.members.filter(m => m.id !== 'Morgan') : [...general.members, person('Morgan')];
    pushVoice();
  }, 12000);
}
