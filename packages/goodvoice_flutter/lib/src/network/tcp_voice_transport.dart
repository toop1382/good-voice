import 'dart:async';
import 'dart:collection';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import '../protocol/voice_packet.dart';
import 'voice_transport.dart';

class TcpVoiceTransport implements VoiceTransport {
  static const int _maxQueueSize = 12;
  static const int _maxFrameSize = 4096;

  final String host;
  final int port;
  @override
  int clientId;
  @override
  int roomId = 0;
  @override
  bool allowSelfEcho = false;

  @override
  String get protocolName => 'TCP';
  @override
  bool get isConnected => _isConnected;

  bool _isConnected = false;
  Socket? _socket;
  StreamSubscription<Uint8List>? _sub;
  Completer<bool>? _handshakeCompleter;
  int _audioSeq = 0;
  int _lastHandshakeMs = 0;
  bool _disposed = false;

  final BytesBuilder _rxBuffer = BytesBuilder(copy: false);
  final Queue<Uint8List> _sendQueue = Queue<Uint8List>();
  bool _isWriting = false;

  final _audioCtrl = StreamController<AudioPacketEvent>.broadcast();
  final _handshakeCtrl = StreamController<double>.broadcast();
  final _roomJoinCtrl = StreamController<bool>.broadcast();
  final _disconnectCtrl = StreamController<void>.broadcast();
  final _heartbeatCtrl = StreamController<double>.broadcast();
  final _userJoinedCtrl = StreamController<UserJoinedEvent>.broadcast();
  final _userLeftCtrl = StreamController<int>.broadcast();

  TcpVoiceTransport({
    required this.host,
    required this.port,
    this.clientId = 0,
  });

  @override
  Stream<AudioPacketEvent> get onAudioReceived => _audioCtrl.stream;
  @override
  Stream<double> get onHandshakeAck => _handshakeCtrl.stream;
  @override
  Stream<bool> get onRoomJoinAck => _roomJoinCtrl.stream;
  @override
  Stream<void> get onDisconnected => _disconnectCtrl.stream;
  @override
  Stream<double> get onHeartbeatAck => _heartbeatCtrl.stream;
  @override
  Stream<UserJoinedEvent> get onUserJoined => _userJoinedCtrl.stream;
  @override
  Stream<int> get onUserLeft => _userLeftCtrl.stream;

  @override
  Future<bool> connect({String metadata = ''}) async {
    if (_disposed) return false;
    try {
      _socket = await Socket.connect(host, port, timeout: const Duration(seconds: 5));
      _socket!.setOption(SocketOption.tcpNoDelay, true);
      _handshakeCompleter = Completer<bool>();
      _isConnected = true;

      _sub = _socket!.listen(
        _onData,
        onError: (_) => _handleClosed(),
        onDone: _handleClosed,
      );

      _lastHandshakeMs = nowUnixMs();
      final metaBytes = Uint8List.fromList(utf8.encode(metadata));
      _enqueueFramed(buildPacket(
        packetType: PacketType.handshake,
        roomId: 0,
        clientId: clientId,
        sequenceNumber: 0,
        sendTimestamp: _lastHandshakeMs,
        payload: metaBytes,
      ));

      await Future.any([
        _handshakeCompleter!.future,
        Future<void>.delayed(const Duration(seconds: 5)),
      ]);

      if (!_handshakeCompleter!.isCompleted || _disposed) {
        await disconnect();
        return false;
      }
      return true;
    } catch (_) {
      await disconnect();
      return false;
    }
  }

  void _onData(Uint8List chunk) {
    _rxBuffer.add(chunk);
    var bytes = _rxBuffer.toBytes();
    var offset = 0;

    while (bytes.length - offset >= 4) {
      final bd = ByteData.sublistView(bytes, offset, offset + 4);
      final msgLen = bd.getUint32(0, Endian.little);
      if (msgLen == 0 || msgLen > _maxFrameSize) {
        _handleClosed();
        return;
      }
      if (bytes.length - offset < 4 + msgLen) {
        break;
      }
      final frame = Uint8List.sublistView(bytes, offset + 4, offset + 4 + msgLen);
      _parsePacket(frame);
      offset += 4 + msgLen;
    }

    _rxBuffer.clear();
    if (offset < bytes.length) {
      _rxBuffer.add(Uint8List.sublistView(bytes, offset));
    }
  }

  @override
  void joinRoom(int roomId, {String metadata = ''}) {
    this.roomId = roomId;
    var metaBytes = Uint8List.fromList(utf8.encode(metadata));
    if (metaBytes.length > VoicePacketHeader.maxPayloadSize) {
      metaBytes = metaBytes.sublist(0, VoicePacketHeader.maxPayloadSize);
    }
    _enqueueFramed(buildPacket(
      packetType: PacketType.roomJoin,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: 0,
      sendTimestamp: nowUnixMs(),
      payload: metaBytes,
    ));
  }

  @override
  void sendAudio(Uint8List opusData) {
    if (!_isConnected || opusData.length > VoicePacketHeader.maxPayloadSize) return;
    _audioSeq = (_audioSeq + 1) & 0xFFFFFFFF;
    _enqueueFramed(buildPacket(
      packetType: PacketType.audio,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: _audioSeq,
      sendTimestamp: nowUnixMs(),
      payload: opusData,
    ));
  }

  @override
  void sendHeartbeat() {
    if (!_isConnected) return;
    _enqueueFramed(buildPacket(
      packetType: PacketType.heartbeat,
      roomId: roomId,
      clientId: clientId,
      sequenceNumber: 0,
      sendTimestamp: nowUnixMs(),
    ));
  }

  void _enqueueFramed(Uint8List packet) {
    if (!_isConnected || _socket == null) return;
    final frame = Uint8List(4 + packet.length);
    ByteData.sublistView(frame, 0, 4).setUint32(0, packet.length, Endian.little);
    frame.setRange(4, frame.length, packet);

    if (_sendQueue.length >= _maxQueueSize) {
      _sendQueue.removeFirst();
    }
    _sendQueue.addLast(frame);
    _pumpSend();
  }

  Future<void> _pumpSend() async {
    if (_isWriting) return;
    _isWriting = true;
    try {
      while (_isConnected && _socket != null && _sendQueue.isNotEmpty) {
        final frame = _sendQueue.removeFirst();
        _socket!.add(frame);
        await _socket!.flush();
      }
    } catch (_) {
      _handleClosed();
    } finally {
      _isWriting = false;
    }
  }

  void _parsePacket(Uint8List buf) {
    final header = tryDeserializeHeader(buf);
    if (header == null) return;
    if (header.payloadLength < 0 ||
        VoicePacketHeader.headerSize + header.payloadLength > buf.length) {
      return;
    }

    switch (header.packetType) {
      case PacketType.handshake:
        clientId = header.clientId;
        if (_handshakeCompleter != null && !_handshakeCompleter!.isCompleted) {
          _handshakeCompleter!.complete(true);
        }
        final rtt = (nowUnixMs() - _lastHandshakeMs).toDouble();
        if (!_handshakeCtrl.isClosed) _handshakeCtrl.add(rtt);
        break;
      case PacketType.roomJoin:
        var ok = false;
        if (header.payloadLength >= 4) {
          final bd = ByteData.sublistView(buf, VoicePacketHeader.headerSize, VoicePacketHeader.headerSize + 4);
          ok = bd.getInt32(0, Endian.little) == 1;
        }
        if (!_roomJoinCtrl.isClosed) _roomJoinCtrl.add(ok);
        break;
      case PacketType.audio:
        if (header.payloadLength > 0 && (allowSelfEcho || header.clientId != clientId)) {
          final payload = Uint8List.fromList(
            buf.sublist(VoicePacketHeader.headerSize, VoicePacketHeader.headerSize + header.payloadLength),
          );
          if (!_audioCtrl.isClosed) {
            _audioCtrl.add(AudioPacketEvent(
              senderId: header.clientId,
              opusData: payload,
              sequenceNumber: header.sequenceNumber,
              sendTimestamp: header.sendTimestamp,
            ));
          }
        }
        break;
      case PacketType.heartbeat:
        final rtt = (nowUnixMs() - header.sendTimestamp).toDouble();
        if (!_heartbeatCtrl.isClosed) _heartbeatCtrl.add(rtt);
        break;
      case PacketType.userJoined:
        final meta = utf8.decode(
          buf.sublist(VoicePacketHeader.headerSize, VoicePacketHeader.headerSize + header.payloadLength),
          allowMalformed: true,
        );
        if (!_userJoinedCtrl.isClosed) {
          _userJoinedCtrl.add(UserJoinedEvent(clientId: header.clientId, metadata: meta));
        }
        break;
      case PacketType.userLeft:
        if (!_userLeftCtrl.isClosed) _userLeftCtrl.add(header.clientId);
        break;
    }
  }

  void _handleClosed() {
    final wasConnected = _isConnected;
    _isConnected = false;
    _sendQueue.clear();
    if (wasConnected && !_disconnectCtrl.isClosed) {
      _disconnectCtrl.add(null);
    }
  }

  @override
  Future<void> disconnect() async {
    final wasConnected = _isConnected;
    _isConnected = false;
    _sendQueue.clear();
    _rxBuffer.clear();
    await _sub?.cancel();
    _sub = null;
    try {
      await _socket?.close();
    } catch (_) {}
    _socket?.destroy();
    _socket = null;
    if (wasConnected && !_disconnectCtrl.isClosed) {
      _disconnectCtrl.add(null);
    }
  }

  @override
  Future<void> dispose() async {
    _disposed = true;
    await disconnect();
    await _audioCtrl.close();
    await _handshakeCtrl.close();
    await _roomJoinCtrl.close();
    await _disconnectCtrl.close();
    await _heartbeatCtrl.close();
    await _userJoinedCtrl.close();
    await _userLeftCtrl.close();
  }
}
