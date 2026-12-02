import 'dart:typed_data';

import 'package:dio/dio.dart';
import 'package:flutter/widgets.dart';

import '../../../json_maps.dart';
import '../../../ui/phosphor_icons.dart';

/// What a model is used for. Mirrors `ModelSlots` on the server.
enum ModelSlot {
  primary('primary'),
  fast('fast'),
  voice('voice'),
  speechToText('stt'),
  textToSpeech('tts'),
  realtime('realtime'),
  embedding('embedding');

  const ModelSlot(this.id);

  final String id;

  static ModelSlot? fromId(String? id) {
    for (final slot in values) {
      if (slot.id == id) return slot;
    }
    return null;
  }

  String get title => switch (this) {
    primary => 'Chat',
    fast => 'Fast tasks',
    voice => 'Voice conversation',
    speechToText => 'Speech to text',
    textToSpeech => 'Text to speech',
    realtime => 'Realtime speech',
    embedding => 'Embeddings',
  };

  String get description => switch (this) {
    primary => 'Conversations, tools, reflection and planning. Needs tool use.',
    fast => 'Memory extraction, reranking and other short jobs. Uses Chat when not set.',
    voice => 'Answers in the streaming voice pipeline. Uses Fast, then Chat, when not set.',
    speechToText =>
      'Dictation, voice notes and live transcription in voice mode.',
    textToSpeech => 'Read aloud and the spoken replies of the voice pipeline.',
    realtime =>
      'One model that listens and speaks, for the native realtime engine.',
    embedding =>
      'Memory and file search. Uses the server’s own model when not set.',
  };

  /// The noun for one model of this kind in the picker ("22 speech models").
  String get noun => switch (this) {
    primary || fast || voice => 'chat model',
    speechToText => 'transcription model',
    textToSpeech => 'speech model',
    realtime => 'realtime model',
    embedding => 'embedding model',
  };

  IconData get icon => switch (this) {
    primary => PhosphorIconsRegular.sparkle,
    fast => PhosphorIconsRegular.lightning,
    voice => PhosphorIconsRegular.chatCircle,
    speechToText => PhosphorIconsRegular.microphone,
    textToSpeech => PhosphorIconsRegular.speakerHigh,
    realtime => PhosphorIconsRegular.waveform,
    embedding => PhosphorIconsRegular.magnifyingGlass,
  };

  bool get hasVoice => this == textToSpeech || this == realtime;
  bool get isLanguage => this == primary || this == fast || this == voice;
}

/// A model provider and its state for this owner.
class ProviderStatus {
  const ProviderStatus({
    required this.id,
    required this.name,
    required this.needsKey,
    required this.keyConfigured,
    required this.preferred,
    required this.slots,
    required this.health,
    this.latencyMs,
    this.lastError,
  });

  factory ProviderStatus.fromJson(Map<String, dynamic> json) {
    final health = jsonObject(json['health']) ?? const {};
    return ProviderStatus(
      id: asJsonString(json['id']) ?? '',
      name: asJsonString(json['name']) ?? asJsonString(json['id']) ?? '',
      needsKey: asJsonBool(json['needsKey']),
      keyConfigured: asJsonBool(json['keyConfigured']),
      preferred: asJsonBool(json['preferred']),
      slots: jsonStrings(json['slots']),
      health: asJsonString(health['status']) ?? 'unknown',
      latencyMs: (health['latencyMs'] as num?)?.toDouble(),
      lastError: asJsonString(health['lastError']),
    );
  }

  final String id;
  final String name;
  final bool needsKey;
  final bool keyConfigured;
  final bool preferred;
  final List<String> slots;

  /// healthy, degraded, down or unknown.
  final String health;
  final double? latencyMs;
  final String? lastError;

  /// Usable now: either keyless (Codex) or with a saved key.
  bool get usable => !needsKey || keyConfigured;

  bool serves(ModelSlot slot) => slots.contains(slot.id);
}

/// The provider and model chosen for one slot.
class ModelAssignment {
  const ModelAssignment({
    required this.provider,
    this.model,
    this.reasoningEffort,
    this.voice,
  });

  factory ModelAssignment.fromJson(Map<String, dynamic> json) =>
      ModelAssignment(
        provider: asJsonString(json['provider']) ?? 'codex',
        model: asJsonString(json['model']),
        reasoningEffort: asJsonString(json['reasoningEffort']),
        voice: asJsonString(json['voice']),
      );

  final String provider;
  final String? model;
  final String? reasoningEffort;
  final String? voice;

  Map<String, Object?> toJson() => {
    'provider': provider,
    'model': model,
    if (reasoningEffort != null) 'reasoningEffort': reasoningEffort,
    if (voice != null) 'voice': voice,
  };

  ModelAssignment copyWith({
    String? model,
    String? reasoningEffort,
    String? voice,
    bool clearEffort = false,
  }) => ModelAssignment(
    provider: provider,
    model: model ?? this.model,
    reasoningEffort: clearEffort
        ? null
        : reasoningEffort ?? this.reasoningEffort,
    voice: voice ?? this.voice,
  );

  @override
  bool operator ==(Object other) =>
      other is ModelAssignment &&
      other.provider == provider &&
      other.model == model &&
      other.reasoningEffort == reasoningEffort &&
      other.voice == voice;

  @override
  int get hashCode => Object.hash(provider, model, reasoningEffort, voice);
}

/// The owner's model routing as `/settings/models` returns it.
class ModelSettingsData {
  const ModelSettingsData({
    required this.assignments,
    required this.fallbacks,
    required this.providers,
  });

  factory ModelSettingsData.fromJson(Map<String, dynamic> json) {
    final assignments = <ModelSlot, ModelAssignment>{};
    final raw = jsonObject(json['assignments']);
    if (raw != null) {
      raw.forEach((key, value) {
        final slot = ModelSlot.fromId(key);
        final map = jsonObject(value);
        if (slot != null && map != null) {
          assignments[slot] = ModelAssignment.fromJson(map);
        }
      });
    } else {
      // A server from before per-purpose routing: one provider for everything.
      final provider = asJsonString(json['provider']) ?? 'codex';
      assignments[ModelSlot.primary] = ModelAssignment(
        provider: provider,
        model: asJsonString(json['chatModel']),
        reasoningEffort: asJsonString(json['reasoningEffort']),
      );
      if (asJsonString(json['fastModel']) case final fast?) {
        assignments[ModelSlot.fast] = ModelAssignment(
          provider: provider,
          model: fast,
        );
      }
      if (asJsonString(json['embeddingModel']) case final embedding?) {
        assignments[ModelSlot.embedding] = ModelAssignment(
          provider: 'openrouter',
          model: embedding,
        );
      }
    }
    final fallbacks = <ModelSlot, List<ModelAssignment>>{};
    jsonObject(json['fallbacks'])?.forEach((key, value) {
      final slot = ModelSlot.fromId(key);
      if (slot != null) {
        fallbacks[slot] = jsonMaps(value)
            .map(ModelAssignment.fromJson)
            .toList();
      }
    });
    final statuses = jsonMaps(json['providerStatuses']);
    return ModelSettingsData(
      assignments: assignments,
      fallbacks: fallbacks,
      providers: statuses.isEmpty
          ? [
              ProviderStatus(
                id: 'codex',
                name: 'Codex (ChatGPT account)',
                needsKey: false,
                keyConfigured: true,
                preferred: false,
                slots: const ['primary', 'fast', 'voice', 'realtime'],
                health: 'unknown',
              ),
              ProviderStatus(
                id: 'openrouter',
                name: 'OpenRouter',
                needsKey: true,
                keyConfigured: asJsonBool(json['openRouterKeyConfigured']),
                preferred: false,
                slots: const ['primary', 'fast', 'voice', 'embedding'],
                health: 'unknown',
              ),
            ]
          : statuses.map(ProviderStatus.fromJson).toList(),
    );
  }

  final Map<ModelSlot, ModelAssignment> assignments;
  final Map<ModelSlot, List<ModelAssignment>> fallbacks;
  final List<ProviderStatus> providers;

  ProviderStatus? provider(String id) {
    for (final provider in providers) {
      if (provider.id == id) return provider;
    }
    return null;
  }

  /// The choice a slot runs with after its fallbacks to other slots.
  ModelAssignment? effective(ModelSlot slot) => switch (slot) {
    ModelSlot.fast =>
      assignments[ModelSlot.fast] ?? assignments[ModelSlot.primary],
    ModelSlot.voice =>
      assignments[ModelSlot.voice] ??
          assignments[ModelSlot.fast] ??
          assignments[ModelSlot.primary],
    _ => assignments[slot],
  };
}

/// One price line: [usd] per [unit] for [kind].
class CatalogPrice {
  const CatalogPrice(this.kind, this.unit, this.usd);

  final String kind;
  final String unit;
  final double usd;
}

/// A model from a provider's live catalog.
class CatalogModel {
  const CatalogModel({
    required this.provider,
    required this.id,
    required this.name,
    required this.slots,
    this.description,
    this.contextLength,
    this.tools = false,
    this.vision = false,
    this.reasoning = false,
    this.efforts = const [],
    this.streaming = false,
    this.prices = const [],
    this.available = true,
    this.unavailable,
  });

  factory CatalogModel.fromJson(Map<String, dynamic> json) {
    final capabilities = jsonObject(json['capabilities']) ?? const {};
    return CatalogModel(
      provider: asJsonString(json['provider']) ?? '',
      id: asJsonString(json['id']) ?? '',
      name: asJsonString(json['name']) ?? asJsonString(json['id']) ?? '',
      description: asJsonString(json['description']),
      slots: jsonStrings(json['slots']),
      contextLength: json['contextLength'] is num
          ? (json['contextLength'] as num).toInt()
          : null,
      tools: asJsonBool(capabilities['tools']),
      vision: asJsonBool(capabilities['vision']),
      reasoning: asJsonBool(capabilities['reasoning']),
      efforts: jsonStrings(capabilities['reasoningEfforts']),
      streaming: asJsonBool(capabilities['streaming']),
      prices: [
        for (final price in jsonMaps(json['pricing']))
          if (price['usd'] is num)
            CatalogPrice(
              asJsonString(price['kind']) ?? '',
              asJsonString(price['unit']) ?? '',
              (price['usd'] as num).toDouble(),
            ),
      ],
      available: asJsonBool(json['available'], true),
      unavailable: asJsonString(json['unavailable']),
    );
  }

  final String provider;
  final String id;
  final String name;
  final String? description;
  final List<String> slots;
  final int? contextLength;
  final bool tools;
  final bool vision;
  final bool reasoning;
  final List<String> efforts;
  final bool streaming;
  final List<CatalogPrice> prices;
  final bool available;
  final String? unavailable;

  double? price(String kind) {
    for (final price in prices) {
      if (price.kind == kind) return price.usd;
    }
    return null;
  }

  /// The price that matters for this kind of model, in its own unit.
  String priceLabel() {
    final characters = price('characters');
    if (characters != null) return '${formatUsd(characters)} per 1M characters';
    final minute = price('audio-duration') ?? price('session-duration');
    if (minute != null) return '${formatUsd(minute)} per minute';
    final input = price('input');
    final output = price('output');
    if (input == 0 && (output ?? 0) == 0) return 'Free';
    if (input != null && output != null && output > 0) {
      return '${formatUsd(input)} / ${formatUsd(output)} per 1M tokens';
    }
    if (input != null) return '${formatUsd(input)} per 1M tokens';
    final audio = price('audio-input');
    if (audio != null) return '${formatUsd(audio)} per 1M audio tokens';
    return '';
  }
}

/// Dollars with enough precision that cheap models never read as \$0.00.
String formatUsd(double value) {
  if (value == 0) return '\$0';
  if (value >= 100) return '\$${value.toStringAsFixed(0)}';
  if (value >= 1) return '\$${_trim(value.toStringAsFixed(2))}';
  if (value >= .01) return '\$${_trim(value.toStringAsFixed(3))}';
  return '\$${_trim(value.toStringAsFixed(5))}';
}

String _trim(String number) => number.contains('.')
    ? number.replaceFirst(RegExp(r'0+$'), '').replaceFirst(RegExp(r'\.$'), '')
    : number;

class CatalogPage {
  const CatalogPage(this.models, this.total, this.errors);

  final List<CatalogModel> models;
  final int total;
  final List<String> errors;
}

class CatalogVoice {
  const CatalogVoice(this.id, this.name, this.description);

  final String id;
  final String name;
  final String? description;
}

class ConnectionTest {
  const ConnectionTest({
    required this.ok,
    this.latencyMs,
    this.firstByteMs,
    this.error,
    this.detail,
  });

  factory ConnectionTest.fromJson(Map<String, dynamic> json) => ConnectionTest(
    ok: asJsonBool(json['ok']),
    latencyMs: asJsonInt(json['latencyMs']),
    firstByteMs: json['firstByteMs'] is num
        ? (json['firstByteMs'] as num).toInt()
        : null,
    error: asJsonString(json['error']),
    detail: asJsonString(json['detail']),
  );

  final bool ok;
  final int? latencyMs;
  final int? firstByteMs;
  final String? error;
  final String? detail;
}

/// The `/settings/models` API.
class ModelSettingsApi {
  ModelSettingsApi(this.http);

  final Dio http;
  static const _base = '/api/v1/settings/models';

  Future<ModelSettingsData> load() async =>
      _data(await http.get<dynamic>(_base));

  Future<ModelSettingsData> saveSlot(
    ModelSlot slot,
    ModelAssignment? assignment, {
    List<ModelAssignment>? fallbacks,
  }) async => _data(
    await http.put<dynamic>(
      _base,
      data: {
        'assignments': {slot.id: assignment?.toJson()},
        'fallbacks': ?(fallbacks == null
            ? null
            : {
                slot.id: [for (final item in fallbacks) item.toJson()],
              }),
      },
    ),
  );

  Future<ModelSettingsData> saveKey(String provider, String key) async => _data(
    await http.put<dynamic>(
      '$_base/providers/$provider/key',
      data: {'value': key},
    ),
  );

  Future<ModelSettingsData> removeKey(String provider) async =>
      _data(await http.delete<dynamic>('$_base/providers/$provider/key'));

  Future<void> checkHealth(String provider) =>
      http.post<dynamic>('$_base/health/$provider');

  Future<CatalogPage> catalog(
    ModelSlot slot, {
    String? provider,
    String? search,
    Set<String> capabilities = const {},
    String? sort,
    CancelToken? cancel,
  }) async {
    final response = await http.get<dynamic>(
      '$_base/catalog',
      queryParameters: {
        'slot': slot.id,
        'provider': ?provider,
        if (search != null && search.trim().isNotEmpty) 'search': search.trim(),
        if (capabilities.isNotEmpty) 'capabilities': capabilities.join(','),
        'sort': ?sort,
      },
      cancelToken: cancel,
    );
    final data = jsonObject(response.data) ?? const {};
    return CatalogPage(
      jsonMaps(data['models']).map(CatalogModel.fromJson).toList(),
      asJsonInt(data['total']),
      [
        for (final error in jsonMaps(data['errors']))
          ?asJsonString(error['message']),
      ],
    );
  }

  Future<List<CatalogVoice>> voices(String provider, String model) async {
    final response = await http.get<dynamic>(
      '$_base/voices',
      queryParameters: {'provider': provider, 'model': model},
    );
    return [
      for (final voice in jsonMaps(response.data))
        if (asJsonString(voice['id']) case final id?)
          CatalogVoice(
            id,
            asJsonString(voice['name']) ?? id,
            asJsonString(voice['description']),
          ),
    ];
  }

  Future<ConnectionTest> test(ModelSlot slot) async {
    final response = await http.post<dynamic>(
      '$_base/test',
      queryParameters: {'slot': slot.id},
    );
    return ConnectionTest.fromJson(jsonObject(response.data) ?? const {});
  }

  /// A short spoken sample of a speech model and voice, as MP3 bytes.
  Future<Uint8List> preview(ModelAssignment assignment) async {
    final response = await http.post<List<int>>(
      '$_base/speech/preview',
      data: {
        'provider': assignment.provider,
        'model': assignment.model,
        'voice': assignment.voice,
      },
      options: Options(responseType: ResponseType.bytes),
    );
    return Uint8List.fromList(response.data ?? const []);
  }

  ModelSettingsData _data(Response<dynamic> response) =>
      ModelSettingsData.fromJson(jsonObject(response.data) ?? const {});
}
