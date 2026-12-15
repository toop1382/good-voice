import 'dart:async';
import 'package:flutter/material.dart';
import 'package:goodvoice_flutter/goodvoice_flutter.dart';

void main() => runApp(const MaterialApp(home: VoiceTestPage(), debugShowCheckedModeBanner: false));

class VoiceTestPage extends StatefulWidget {
  const VoiceTestPage({super.key});

  @override
  State<VoiceTestPage> createState() => _VoiceTestPageState();
}

class _VoiceTestPageState extends State<VoiceTestPage> {
  final _hostCtrl = TextEditingController(text: '192.168.1.10');
  final _roomCtrl = TextEditingController(text: '100');

  VoiceProtocol _protocol = VoiceProtocol.udp;
  GoodVoiceClient? _client;
  VoiceConnectionState _state = VoiceConnectionState.disconnected;
  DiagnosticsSnapshot _diag = const DiagnosticsSnapshot();
  bool _muted = false;
  bool _vad = false;
  bool _echoSelf = false;
  StreamSubscription<dynamic>? _stateSub;
  StreamSubscription<dynamic>? _diagSub;

  Future<void> _connect() async {
    await _disconnect();
    final c = createFlutterVoiceClient(
      host: _hostCtrl.text.trim(),
      protocol: _protocol,
      enableVad: _vad,
      echoSelf: _echoSelf,
    );
    _client = c;
    _stateSub = c.onStateChanged.listen((s) {
      if (mounted) setState(() => _state = s);
    });
    _diagSub = c.onDiagnostics.listen((d) {
      if (mounted) setState(() => _diag = d);
    });

    final ok = await c.connect(metadata: '{"platform":"flutter"}');
    if (ok) {
      await c.joinRoom(int.tryParse(_roomCtrl.text.trim()) ?? 100);
    }
  }

  Future<void> _disconnect() async {
    await _stateSub?.cancel();
    await _diagSub?.cancel();
    await _client?.dispose();
    _client = null;
    if (mounted) setState(() => _state = VoiceConnectionState.disconnected);
  }

  @override
  void dispose() {
    _disconnect();
    _hostCtrl.dispose();
    _roomCtrl.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final connected = _state == VoiceConnectionState.connected || _state == VoiceConnectionState.inRoom;
    return Scaffold(
      backgroundColor: const Color(0xFF0B0E17),
      appBar: AppBar(title: const Text('GoodVoice Flutter'), backgroundColor: const Color(0xFF121522)),
      body: Padding(
        padding: const EdgeInsets.all(16),
        child: ListView(
          children: [
            TextField(controller: _hostCtrl, style: const TextStyle(color: Colors.white), decoration: const InputDecoration(labelText: 'Server Host')),
            const SizedBox(height: 8),
            TextField(controller: _roomCtrl, style: const TextStyle(color: Colors.white), decoration: const InputDecoration(labelText: 'Room ID'), keyboardType: TextInputType.number),
            const SizedBox(height: 12),
            SegmentedButton<VoiceProtocol>(
              segments: const [
                ButtonSegment(value: VoiceProtocol.udp, label: Text('UDP')),
                ButtonSegment(value: VoiceProtocol.tcp, label: Text('TCP')),
                ButtonSegment(value: VoiceProtocol.webSocket, label: Text('WS')),
              ],
              selected: {_protocol},
              onSelectionChanged: connected ? null : (v) => setState(() => _protocol = v.first),
            ),
            const SizedBox(height: 12),
            ElevatedButton(
              onPressed: connected ? _disconnect : _connect,
              child: Text(connected ? 'DISCONNECT' : 'CONNECT & JOIN'),
            ),
            const SizedBox(height: 12),
            SwitchListTile(
              title: const Text('Mute Mic', style: TextStyle(color: Colors.white)),
              value: _muted,
              onChanged: (v) {
                setState(() => _muted = v);
                _client?.setMuted(v);
              },
            ),
            SwitchListTile(
              title: const Text('Adaptive VAD', style: TextStyle(color: Colors.white)),
              value: _vad,
              onChanged: (v) {
                setState(() => _vad = v);
                _client?.setVadEnabled(v);
              },
            ),
            SwitchListTile(
              title: const Text('Echo Self', style: TextStyle(color: Colors.white)),
              value: _echoSelf,
              onChanged: (v) {
                setState(() => _echoSelf = v);
                _client?.setEchoSelf(v);
              },
            ),
            const Divider(),
            Text(
              'State: ${_state.name} | ClientId: ${_client?.clientId ?? 0}\n'
              'RTT: ${_diag.rttMs.toStringAsFixed(1)} ms | Jitter: ${_diag.avgJitterMs.toStringAsFixed(1)} ms\n'
              'Loss: ${_diag.packetLossPercent.toStringAsFixed(1)}% | Tx: ${_diag.sendKbps.toStringAsFixed(1)} kbps | Rx: ${_diag.recvKbps.toStringAsFixed(1)} kbps',
              style: const TextStyle(color: Colors.white70, fontFamily: 'monospace'),
            ),
          ],
        ),
      ),
    );
  }
}
