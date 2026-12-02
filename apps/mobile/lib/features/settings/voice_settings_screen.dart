import 'dart:async';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';

import '../../json_maps.dart';
import '../../theme.dart';
import '../../ui/jarvis_ui.dart';
import '../../ui/phosphor_icons.dart';
import '../../ui/feature_kit.dart';
import '../voice/chat_gpt_voices.dart';

/// Voice engine, speaker voice, hands-free listening, captions and measured latency.
class VoiceSettingsScreen extends StatefulWidget {
  const VoiceSettingsScreen({required this.http, super.key});

  final Dio http;

  @override
  State<VoiceSettingsScreen> createState() => _VoiceSettingsScreenState();
}

class _VoiceSettingsScreenState extends State<VoiceSettingsScreen> {
  Map<String, dynamic> _settings = const {};
  Map<String, dynamic>? _metrics;
  bool _loading = true;
  String? _error;
  int _requestRevision = 0;

  @override
  void initState() {
    super.initState();
    unawaited(_load());
  }

  Future<void> _load() async {
    final revision = ++_requestRevision;
    try {
      final response = await widget.http.get<dynamic>('/api/v1/settings/voice');
      if (!mounted || revision != _requestRevision) return;
      setState(() {
        _settings = jsonObject(response.data) ?? const {};
        _loading = false;
        _error = null;
      });
      unawaited(_loadMetrics());
    } on DioException catch (error) {
      if (!mounted || revision != _requestRevision) return;
      setState(() {
        _loading = false;
        _error =
            firstProblemMessage(error.response?.data) ??
            'Could not load voice settings.';
      });
    } catch (_) {
      if (!mounted || revision != _requestRevision) return;
      setState(() {
        _loading = false;
        _error = 'Could not load voice settings.';
      });
    }
  }

  /// Latency Jarvis measured in recent voice turns; best effort.
  Future<void> _loadMetrics() async {
    try {
      final response = await widget.http.get<dynamic>('/api/v1/voice/metrics');
      if (mounted) setState(() => _metrics = jsonObject(response.data));
    } on DioException {
      // Older servers do not measure voice latency.
    }
  }

  String get _engine => asJsonString(_settings['engine']) ?? 'codex-realtime';

  List<Map<String, dynamic>> get _engines => jsonMaps(_settings['engines']);

  String? get _voice => asJsonString(_settings['voice']);

  List<Map<String, dynamic>> get _voices => jsonMaps(_settings['voices']);

  Future<void> _save(Map<String, dynamic> next) async {
    final previous = _settings;
    setState(() {
      _settings = next;
      _error = null;
    });
    try {
      final response = await widget.http.put<dynamic>(
        '/api/v1/settings/voice',
        data: {
          'handsFree': asJsonBool(next['handsFree'], true),
          'captions': asJsonBool(next['captions'], true),
          'voice':
              asJsonString(next['voice']) ?? asJsonString(next['defaultVoice']),
          'engine': ?asJsonString(next['engine']),
          'backchannels': asJsonBool(next['backchannels'], true),
          'speculation': asJsonBool(next['speculation'], true),
        },
      );
      if (mounted) {
        setState(() => _settings = jsonObject(response.data) ?? next);
      }
    } on DioException catch (error) {
      if (!mounted) return;
      setState(() {
        _settings = previous;
        _error =
            firstProblemMessage(error.response?.data) ??
            'Could not save voice settings.';
      });
    } catch (_) {
      if (!mounted) return;
      setState(() {
        _settings = previous;
        _error = 'Could not save voice settings.';
      });
    }
  }

  Future<void> _set(String key, bool value) =>
      _save({..._settings, key: value});

  Future<void> _setVoice(String voice) => _save({..._settings, 'voice': voice});

  Future<void> _setEngine(String engine) =>
      _save({..._settings, 'engine': engine});

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const PageTitle('Voice')),
    body: _loading
        ? const LoadingState()
        : ListView(
            padding: const EdgeInsets.fromLTRB(16, 8, 16, 32),
            children: [
              if (_error != null)
                InlineNotice(
                  message: _error!,
                  tone: NoticeTone.danger,
                  margin: const EdgeInsets.only(bottom: 12),
                ),
              ContentWidth(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    if (_engines.isNotEmpty) ...[
                      const GroupLabel('Engine'),
                      for (final engine in _engines) _engineOption(engine),
                      if (_engine == 'cascade') _pipelineSwitches(),
                      _metricsCard(),
                    ],
                    if (_engine != 'codex-realtime') ...[
                      const SizedBox(height: 8),
                      Text(
                        'The speaker voice of this engine is chosen with its model in Settings → Models.',
                        style: TextStyle(
                          color: JarvisColors.of(context).inkSoft,
                        ),
                      ),
                    ],
                    const GroupLabel('Codex voice'),
                    Text(
                      _voices.isEmpty
                          ? 'Voice uses the ChatGPT voice model in the installed Codex CLI. Its voice list will appear here once that CLI can be reached.'
                          : 'These are the voice-mode voices from the installed Codex CLI. A new session uses the CLI default until you pick another.',
                    ),
                    const SizedBox(height: 12),
                    if (asJsonString(_settings['catalogError']) != null)
                      InlineNotice(
                        message: asJsonString(_settings['catalogError'])!,
                        tone: NoticeTone.warning,
                        margin: const EdgeInsets.only(bottom: 12),
                      ),
                    if (_voices.isNotEmpty)
                      SurfaceCard(
                        padding: const EdgeInsets.symmetric(vertical: 6),
                        child: Column(
                          children: [
                            for (final voice in _voices)
                              ListTile(
                                key: Key('voice-${asJsonString(voice['id'])}'),
                                leading: Icon(
                                  _voice == asJsonString(voice['id'])
                                      ? PhosphorIconsRegular.waveform
                                      : PhosphorIconsRegular.microphone,
                                  color: _voice == asJsonString(voice['id'])
                                      ? JarvisColors.of(context).ink
                                      : JarvisColors.of(context).muted,
                                ),
                                title: Text(
                                  asJsonString(voice['name']) ??
                                      voiceLabel(asJsonString(voice['id'])),
                                ),
                                subtitle: Text(
                                  asJsonBool(voice['isDefault'])
                                      ? 'Codex default'
                                      : 'Installed CLI',
                                ),
                                trailing: _voice == asJsonString(voice['id'])
                                    ? const Icon(PhosphorIconsRegular.check)
                                    : null,
                                onTap: asJsonString(voice['id']) == null
                                    ? null
                                    : () => unawaited(
                                        _setVoice(asJsonString(voice['id'])!),
                                      ),
                              ),
                          ],
                        ),
                      ),
                    const SizedBox(height: 12),
                    SurfaceCard(
                      padding: const EdgeInsets.symmetric(vertical: 6),
                      child: Column(
                        children: [
                          SwitchListTile(
                            secondary: const Icon(
                              PhosphorIconsRegular.microphone,
                            ),
                            title: const Text('Hands-free'),
                            subtitle: const Text(
                              'Keep the microphone open and interrupt by speaking',
                            ),
                            value: asJsonBool(_settings['handsFree'], true),
                            onChanged: (value) =>
                                unawaited(_set('handsFree', value)),
                          ),
                          SwitchListTile(
                            secondary: const Icon(
                              PhosphorIconsRegular.waveform,
                            ),
                            title: const Text('Captions'),
                            subtitle: const Text(
                              'Show live transcripts while you talk with Jarvis',
                            ),
                            value: asJsonBool(_settings['captions'], true),
                            onChanged: (value) =>
                                unawaited(_set('captions', value)),
                          ),
                        ],
                      ),
                    ),
                  ],
                ),
              ),
            ],
          ),
  );

  Widget _engineOption(Map<String, dynamic> engine) {
    final colors = JarvisColors.of(context);
    final id = asJsonString(engine['id']) ?? '';
    final selected = id == _engine;
    final ready = asJsonBool(engine['ready']);
    final model = asJsonString(engine['model']);
    final reason = asJsonString(engine['reason']);
    return Padding(
      padding: const EdgeInsets.only(bottom: 8),
      child: Semantics(
        selected: selected,
        button: true,
        label: asJsonString(engine['name']),
        excludeSemantics: true,
        child: Material(
          color: selected ? colors.accentSoft : colors.surface,
          shape: RoundedRectangleBorder(
            borderRadius: BorderRadius.circular(18),
            side: BorderSide(
              color: selected ? colors.accent : colors.outline,
              width: 1.5,
            ),
          ),
          child: InkWell(
            key: Key('engine-$id'),
            borderRadius: BorderRadius.circular(18),
            onTap: !ready || selected ? null : () => unawaited(_setEngine(id)),
            child: Padding(
              padding: const EdgeInsets.fromLTRB(14, 12, 12, 12),
              child: Row(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          asJsonString(engine['name']) ?? id,
                          style: const TextStyle(fontWeight: FontWeight.w600),
                        ),
                        Text(
                          ready && model != null && model.isNotEmpty
                              ? model
                              : asJsonString(engine['description']) ?? '',
                          style: TextStyle(
                            color: colors.inkSoft,
                            fontSize: 13.5,
                          ),
                        ),
                        if (!ready && reason != null)
                          Padding(
                            padding: const EdgeInsets.only(top: 4),
                            child: Row(
                              crossAxisAlignment: CrossAxisAlignment.start,
                              children: [
                                Icon(
                                  PhosphorIconsRegular.info,
                                  size: 16,
                                  color: colors.warning,
                                ),
                                const SizedBox(width: 6),
                                Flexible(
                                  child: Text(
                                    reason,
                                    style: TextStyle(
                                      color: colors.warning,
                                      fontSize: 13,
                                    ),
                                  ),
                                ),
                              ],
                            ),
                          ),
                      ],
                    ),
                  ),
                  if (selected)
                    Icon(
                      PhosphorIconsRegular.checkCircle,
                      color: colors.accent,
                    ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
  }

  Widget _pipelineSwitches() => SurfaceCard(
    padding: const EdgeInsets.symmetric(vertical: 6),
    child: Column(
      children: [
        SwitchListTile(
          key: const Key('voice-speculation'),
          title: const Text('Answer early'),
          subtitle: const Text(
            'Start the reply in your pause and drop it if you keep talking. Nothing is done until you finish.',
          ),
          value: asJsonBool(_settings['speculation'], true),
          onChanged: (value) => unawaited(_set('speculation', value)),
        ),
        SwitchListTile(
          key: const Key('voice-backchannels'),
          title: const Text('Short acknowledgments'),
          subtitle: const Text('“Mm-hm” while you think aloud for a while'),
          value: asJsonBool(_settings['backchannels'], true),
          onChanged: (value) => unawaited(_set('backchannels', value)),
        ),
      ],
    ),
  );

  Widget _metricsCard() {
    final colors = JarvisColors.of(context);
    final metrics = _metrics;
    final turns = asJsonInt(metrics?['turns']);
    const labels = {
      'perceived': 'Heard you',
      'speculative_response': 'Early answer',
      'response': 'Answer',
      'interruption': 'Interrupt',
    };
    final rows = [
      for (final row in jsonMaps(metrics?['metrics']))
        if (labels.containsKey(asJsonString(row['metric']))) row,
    ];
    return Padding(
      padding: const EdgeInsets.only(top: 8),
      child: SurfaceCard(
        key: const Key('voice-metrics'),
        padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Text(
              turns == 0
                  ? 'MEASURED LATENCY'
                  : 'MEASURED · LAST $turns ${turns == 1 ? 'TURN' : 'TURNS'}',
              style: JarvisType.capsOf(context),
            ),
            const SizedBox(height: 8),
            if (turns == 0 || rows.every((row) => row['p50'] == null))
              Text(
                'Talk with Jarvis in voice mode and the time it takes to respond shows here.',
                style: TextStyle(color: colors.inkSoft),
              )
            else ...[
              for (final row in rows)
                if (row['p50'] is num)
                  _metricRow(
                    labels[asJsonString(row['metric'])]!,
                    (row['p50'] as num).toDouble(),
                    (row['target'] as num?)?.toDouble(),
                  ),
              const SizedBox(height: 4),
              Text(
                'Median in milliseconds. The line marks each target; a bar past it missed.',
                style: TextStyle(color: colors.muted, fontSize: 12.5),
              ),
            ],
          ],
        ),
      ),
    );
  }

  Widget _metricRow(String label, double value, double? target) {
    final colors = JarvisColors.of(context);
    final scale = (target ?? value) * 2;
    final over = target != null && value > target;
    return Semantics(
      label:
          '$label ${value.round()} milliseconds${target == null ? '' : ', target ${target.round()}${over ? ', missed' : ', met'}'}',
      excludeSemantics: true,
      child: Padding(
        padding: const EdgeInsets.symmetric(vertical: 5),
        child: Row(
          children: [
            SizedBox(
              width: 96,
              child: Text(label, style: const TextStyle(fontSize: 13.5)),
            ),
            Expanded(
              child: LayoutBuilder(
                builder: (context, constraints) {
                  final width = constraints.maxWidth;
                  return SizedBox(
                    height: 14,
                    child: Stack(
                      clipBehavior: Clip.none,
                      children: [
                        Positioned.fill(
                          top: 3,
                          bottom: 3,
                          child: DecoratedBox(
                            decoration: BoxDecoration(
                              color: colors.surfaceMuted,
                              borderRadius: BorderRadius.circular(8),
                            ),
                          ),
                        ),
                        Positioned(
                          left: 0,
                          top: 3,
                          bottom: 3,
                          width: width * (value / scale).clamp(.02, 1.0),
                          child: DecoratedBox(
                            decoration: BoxDecoration(
                              color: over ? colors.warning : colors.accent,
                              borderRadius: BorderRadius.circular(8),
                            ),
                          ),
                        ),
                        if (target != null)
                          Positioned(
                            left: width * (target / scale) - 1,
                            top: 0,
                            bottom: 0,
                            width: 2,
                            child: ColoredBox(color: colors.ink),
                          ),
                      ],
                    ),
                  );
                },
              ),
            ),
            SizedBox(
              width: 56,
              child: Text(
                '${value.round()}',
                textAlign: TextAlign.right,
                style: const TextStyle(
                  fontFeatures: [FontFeature.tabularFigures()],
                ),
              ),
            ),
          ],
        ),
      ),
    );
  }
}
