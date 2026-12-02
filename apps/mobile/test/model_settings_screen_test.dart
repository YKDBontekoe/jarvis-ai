import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:jarvis_mobile/features/settings/model_settings_screen.dart';
import 'package:jarvis_mobile/features/settings/models/model_catalog.dart';
import 'package:jarvis_mobile/features/settings/models/speech_preview_player.dart';

import 'support/fixture_http.dart';

Map<String, Object?> _provider(
  String id,
  String name, {
  bool needsKey = true,
  bool configured = false,
  bool preferred = false,
  List<String> slots = const [
    'primary',
    'fast',
    'voice',
    'embedding',
    'stt',
    'tts',
    'realtime',
  ],
  String health = 'unknown',
  double? latency,
}) => {
  'id': id,
  'name': name,
  'needsKey': needsKey,
  'keyConfigured': configured,
  'preferred': preferred,
  'slots': slots,
  'health': {
    'provider': id,
    'status': health,
    'latencyMs': latency,
    'recentFailures': 0,
  },
};

Map<String, Object?> _settings({
  Map<String, Object?> assignments = const {
    'primary': {'provider': 'codex', 'model': 'gpt-5.4'},
  },
  Map<String, Object?> fallbacks = const {},
  bool vercelKey = false,
}) => {
  'provider': 'codex',
  'chatModel': 'gpt-5.4',
  'openRouterKeyConfigured': false,
  'providers': ['codex', 'openrouter', 'vercel'],
  'version': 2,
  'assignments': assignments,
  'fallbacks': fallbacks,
  'slots': ['primary', 'fast', 'embedding', 'stt', 'tts', 'realtime', 'voice'],
  'providerStatuses': [
    _provider(
      'vercel',
      'Vercel AI Gateway',
      configured: vercelKey,
      preferred: true,
      health: vercelKey ? 'healthy' : 'unknown',
      latency: vercelKey ? 118 : null,
    ),
    _provider(
      'openrouter',
      'OpenRouter',
      slots: const ['primary', 'fast', 'voice', 'embedding', 'stt', 'tts'],
    ),
    _provider('elevenlabs', 'ElevenLabs', slots: const ['stt', 'tts']),
    _provider(
      'codex',
      'Codex (ChatGPT account)',
      needsKey: false,
      configured: false,
      slots: const ['primary', 'fast', 'voice', 'realtime'],
    ),
  ],
};

Map<String, Object?> _codex({String installed = '0.167.0'}) => {
  'installedVersion': installed,
  'pinnedVersion': '0.167.0',
  'matchesPinnedVersion': installed == '0.167.0',
  'usingManagedInstall': false,
  'error': null,
  'models': const <Object>[],
};

Map<String, Object?> _model(
  String id,
  String name,
  List<String> slots, {
  List<Map<String, Object?>> pricing = const [],
  bool streaming = false,
  bool tools = false,
  List<String> efforts = const [],
  bool available = true,
}) => {
  'provider': 'vercel',
  'id': id,
  'name': name,
  'slots': slots,
  'inputModalities': ['text'],
  'outputModalities': ['audio'],
  'capabilities': {
    'tools': tools,
    'streaming': streaming,
    'reasoning': efforts.isNotEmpty,
    'reasoningEfforts': efforts,
  },
  'pricing': pricing,
  'available': available,
  'unavailable': available ? null : 'Not on this plan.',
};

class _FakePlayer implements SpeechPreviewPlayer {
  final played = <Uint8List>[];

  @override
  Future<void> play(Uint8List audio, {String mimeType = 'audio/mpeg'}) async =>
      played.add(audio);

  @override
  Future<void> stop() async {}
}

void main() {
  late FixtureHttp http;
  late _FakePlayer player;

  setUp(() {
    http = FixtureHttp();
    player = _FakePlayer();
    speechPreviewPlayer = player;
    http.on('GET', '/api/v1/settings/models/codex', _codex());
  });

  Future<void> show(WidgetTester tester) async {
    tester.view.physicalSize = const Size(900, 2400);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(
      MaterialApp(home: ModelSettingsScreen(http: http.client())),
    );
    await tester.pumpAndSettle();
  }

  testWidgets('lists every provider and what each model does', (tester) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    await show(tester);

    expect(find.text('Vercel AI Gateway'), findsOneWidget);
    expect(
      find.textContaining(RegExp('recommended', caseSensitive: false)),
      findsOneWidget,
    );
    expect(find.byKey(const Key('add-key-vercel')), findsOneWidget);
    expect(find.byKey(const Key('add-key-codex')), findsNothing);
    for (final slot in ModelSlot.values) {
      expect(find.byKey(Key('slot-${slot.id}')), findsOneWidget);
    }
    expect(find.text('gpt-5.4'), findsOneWidget);
    expect(find.text('Same as chat'), findsNWidgets(2));
    expect(find.text('Server default'), findsOneWidget);
  });

  testWidgets('saving a provider key sends it once and confirms', (
    tester,
  ) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    http.on(
      'PUT',
      '/api/v1/settings/models/providers/vercel/key',
      _settings(vercelKey: true),
    );
    await show(tester);

    await tester.tap(find.byKey(const Key('add-key-vercel')));
    await tester.pumpAndSettle();
    await tester.enterText(find.byKey(const Key('provider-key')), 'vck_secret');
    await tester.pump();
    await tester.tap(find.byKey(const Key('save-provider-key')));
    await tester.pumpAndSettle();

    expect(
      http
          .sent('PUT', '/api/v1/settings/models/providers/vercel/key')
          .single
          .body,
      {'value': 'vck_secret'},
    );
    expect(find.text('Vercel AI Gateway key saved.'), findsOneWidget);
    expect(find.textContaining('Healthy · 118 ms'), findsOneWidget);
    expect(find.text('vck_secret'), findsNothing);
  });

  testWidgets(
    'a speech model is picked from speech models only, previewed and saved with its voice',
    (tester) async {
      http.on('GET', '/api/v1/settings/models', _settings(vercelKey: true));
      http.on('GET', '/api/v1/settings/models/catalog', {
        'slot': 'tts',
        'total': 2,
        'errors': const <Object>[],
        'models': [
          _model(
            'elevenlabs/eleven-flash-v2.5',
            'Eleven Flash v2.5',
            ['tts'],
            streaming: true,
            pricing: [
              {'kind': 'characters', 'unit': '1M characters', 'usd': 40},
            ],
          ),
          _model(
            'openai/tts-1',
            'TTS-1',
            ['tts'],
            pricing: [
              {'kind': 'characters', 'unit': '1M characters', 'usd': 15},
            ],
          ),
        ],
      });
      http.on('GET', '/api/v1/settings/models/voices', [
        {
          'id': 'hpp4J3VqNfWAUOO0d1Us',
          'name': 'Bella',
          'description': 'Warm, professional',
        },
        {'id': 'CwhRBWXzGAHq8TQ4Fs17', 'name': 'Roger'},
      ]);
      http.on('POST', '/api/v1/settings/models/speech/preview', [1, 2, 3]);
      http.on(
        'PUT',
        '/api/v1/settings/models',
        _settings(
          vercelKey: true,
          assignments: {
            'primary': {'provider': 'codex', 'model': 'gpt-5.4'},
            'tts': {
              'provider': 'vercel',
              'model': 'elevenlabs/eleven-flash-v2.5',
              'voice': 'hpp4J3VqNfWAUOO0d1Us',
            },
          },
        ),
      );
      await show(tester);

      await tester.tap(find.byKey(const Key('slot-tts')));
      await tester.pumpAndSettle();
      expect(find.text('Text to speech'), findsWidgets);
      await tester.tap(find.byKey(const Key('slot-model')));
      await tester.pumpAndSettle();

      final query = http
          .sent('GET', '/api/v1/settings/models/catalog')
          .last
          .query;
      expect(query['slot'], 'tts');
      expect(query['provider'], 'vercel');
      expect(find.text('Choose a speech model'), findsOneWidget);
      expect(find.text('\$40 per 1M characters'), findsOneWidget);
      expect(find.text('2 speech models'), findsOneWidget);

      await tester.tap(find.byKey(const Key('capability-streaming')));
      await tester.pumpAndSettle();
      expect(
        http
            .sent('GET', '/api/v1/settings/models/catalog')
            .last
            .query['capabilities'],
        'streaming',
      );

      await tester.tap(
        find.byKey(const Key('model-elevenlabs/eleven-flash-v2.5')),
      );
      await tester.pumpAndSettle();
      expect(find.text('Eleven Flash v2.5'), findsOneWidget);
      expect(find.textContaining('Bella'), findsOneWidget);

      await tester.tap(find.byKey(const Key('slot-preview')));
      await tester.pumpAndSettle();
      expect(player.played, hasLength(1));
      final preview =
          http
                  .sent('POST', '/api/v1/settings/models/speech/preview')
                  .single
                  .body
              as Map;
      expect(preview['voice'], 'hpp4J3VqNfWAUOO0d1Us');

      await tester.tap(find.byKey(const Key('slot-save')));
      await tester.pumpAndSettle();
      final saved =
          http.sent('PUT', '/api/v1/settings/models').single.body as Map;
      expect(saved['assignments'], {
        'tts': {
          'provider': 'vercel',
          'model': 'elevenlabs/eleven-flash-v2.5',
          'voice': 'hpp4J3VqNfWAUOO0d1Us',
        },
      });
      expect(find.text('Text to speech model saved.'), findsOneWidget);
      expect(find.text('elevenlabs/eleven-flash-v2.5'), findsOneWidget);
    },
  );

  testWidgets('unavailable models are shown but cannot be picked', (
    tester,
  ) async {
    http.on('GET', '/api/v1/settings/models', _settings(vercelKey: true));
    http.on('GET', '/api/v1/settings/models/catalog', {
      'total': 1,
      'errors': const <Object>[],
      'models': [
        _model('openai/gpt-live-1', 'GPT Live', ['realtime'], available: false),
      ],
    });
    await show(tester);
    await tester.tap(find.byKey(const Key('slot-realtime')));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('slot-provider-vercel')));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('slot-model')));
    await tester.pumpAndSettle();

    expect(find.text('Not on this plan.'), findsOneWidget);
    await tester.tap(find.byKey(const Key('model-openai/gpt-live-1')));
    await tester.pumpAndSettle();
    expect(find.text('Choose a realtime model'), findsOneWidget);
  });

  testWidgets('the server’s compatibility message appears in the sheet', (
    tester,
  ) async {
    http.on('GET', '/api/v1/settings/models', _settings(vercelKey: true));
    http.on('GET', '/api/v1/settings/models/catalog', {
      'total': 1,
      'errors': const <Object>[],
      'models': [
        _model(
          'deepseek/deepseek-v4.1-flash',
          'DeepSeek V4.1 Flash',
          ['primary', 'fast', 'voice'],
          tools: true,
          efforts: const ['low', 'high'],
        ),
      ],
    });
    http.on('PUT', '/api/v1/settings/models', {
      'errors': {
        'chatModel': ['This account cannot use the model right now.'],
      },
    }, status: 400);
    await show(tester);
    await tester.tap(find.byKey(const Key('slot-primary')));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('slot-provider-vercel')));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('slot-model')));
    await tester.pumpAndSettle();
    await tester.tap(
      find.byKey(const Key('model-deepseek/deepseek-v4.1-flash')),
    );
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('slot-effort')), findsOneWidget);
    await tester.tap(find.byKey(const Key('slot-save')));
    await tester.pumpAndSettle();

    expect(
      find.text('This account cannot use the model right now.'),
      findsOneWidget,
    );
  });

  testWidgets('the test button reports latency for a slot', (tester) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    http.on('POST', '/api/v1/settings/models/test', {
      'ok': true,
      'provider': 'codex',
      'model': 'gpt-5.4',
      'latencyMs': 840,
      'firstByteMs': 610,
    });
    await show(tester);
    await tester.tap(find.byKey(const Key('test-slot-primary')));
    await tester.pumpAndSettle();

    expect(
      http.sent('POST', '/api/v1/settings/models/test').single.query['slot'],
      'primary',
    );
    expect(find.textContaining('Answered in 840 ms'), findsOneWidget);
    expect(find.textContaining('first output after 610 ms'), findsOneWidget);
  });

  testWidgets('removing a key confirms and names what falls back', (
    tester,
  ) async {
    http.on(
      'GET',
      '/api/v1/settings/models',
      _settings(
        vercelKey: true,
        assignments: {
          'primary': {'provider': 'vercel', 'model': 'openai/gpt-5-mini'},
        },
      ),
    );
    http.on(
      'DELETE',
      '/api/v1/settings/models/providers/vercel/key',
      _settings(),
    );
    await show(tester);
    await tester.tap(find.byKey(const Key('remove-key-vercel')));
    await tester.pumpAndSettle();
    expect(
      find.textContaining('These go back to their defaults: chat.'),
      findsOneWidget,
    );
    await tester.tap(find.text('Remove key'));
    await tester.pumpAndSettle();
    expect(
      http.sent('DELETE', '/api/v1/settings/models/providers/vercel/key'),
      hasLength(1),
    );
    expect(find.text('Vercel AI Gateway key removed.'), findsOneWidget);
  });

  testWidgets(
    'a server from before per-purpose models still shows its choice',
    (tester) async {
      http.on('GET', '/api/v1/settings/models', {
        'provider': 'openrouter',
        'chatModel': 'anthropic/claude-sonnet-4.5',
        'fastModel': null,
        'reasoningEffort': null,
        'embeddingModel': 'openai/text-embedding-3-small',
        'openRouterKeyConfigured': true,
        'providers': ['codex', 'openrouter'],
      });
      await show(tester);
      expect(find.text('anthropic/claude-sonnet-4.5'), findsOneWidget);
      expect(find.text('openai/text-embedding-3-small'), findsOneWidget);
      expect(find.text('OpenRouter'), findsOneWidget);
    },
  );

  testWidgets('shows embedding indexing progress on the embeddings row', (
    tester,
  ) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    http.on('GET', '/api/v1/settings/models/embedding', {
      'source': 'local',
      'model': 'nomic',
      'activeMemories': 130,
      'embeddedMemories': 128,
    });
    await show(tester);
    expect(find.textContaining('128 of 130 memories indexed'), findsOneWidget);
  });

  testWidgets('shows the Codex version as managed by Jarvis', (tester) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    await show(tester);
    expect(find.text('Managed by Jarvis'), findsOneWidget);
    expect(
      find.textContaining('Jarvis keeps Codex at 0.167.0'),
      findsOneWidget,
    );
  });

  testWidgets('says Jarvis switches to its Codex version when another runs', (
    tester,
  ) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    http.on(
      'GET',
      '/api/v1/settings/models/codex',
      _codex(installed: '0.145.0'),
    );
    await show(tester);
    expect(find.text('Being updated'), findsOneWidget);
    expect(find.textContaining('switches to 0.167.0'), findsOneWidget);
  });

  testWidgets('a non-object Codex payload does not crash model settings', (
    tester,
  ) async {
    http.on('GET', '/api/v1/settings/models', _settings());
    http.on('GET', '/api/v1/settings/models/codex', <Object>[]);
    await show(tester);
    expect(tester.takeException(), isNull);
    expect(
      find.text(
        'Could not load the models supported by the installed Codex CLI.',
      ),
      findsOneWidget,
    );
  });

  test('prices keep enough precision for cheap models', () {
    expect(formatUsd(0.02), '\$0.02');
    expect(formatUsd(0.003667), '\$0.00367');
    expect(formatUsd(40), '\$40');
    expect(formatUsd(0.1), '\$0.1');
    expect(
      CatalogModel.fromJson(
        _model(
          'a',
          'A',
          ['primary'],
          pricing: [
            {'kind': 'input', 'unit': '1M tokens', 'usd': 0.1},
            {'kind': 'output', 'unit': '1M tokens', 'usd': 0.4},
          ],
        ),
      ).priceLabel(),
      '\$0.1 / \$0.4 per 1M tokens',
    );
  });
}
