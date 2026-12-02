import 'dart:typed_data';

import 'package:audioplayers/audioplayers.dart';

/// Plays a short spoken sample in Settings. Tests replace [speechPreviewPlayer].
abstract class SpeechPreviewPlayer {
  Future<void> play(Uint8List audio, {String mimeType = 'audio/mpeg'});
  Future<void> stop();
}

class _AudioPlayersPreview implements SpeechPreviewPlayer {
  AudioPlayer? _player;

  @override
  Future<void> play(Uint8List audio, {String mimeType = 'audio/mpeg'}) async {
    final player = _player ??= AudioPlayer();
    await player.stop();
    await player.play(BytesSource(audio, mimeType: mimeType));
  }

  @override
  Future<void> stop() async => _player?.stop();
}

SpeechPreviewPlayer speechPreviewPlayer = _AudioPlayersPreview();
