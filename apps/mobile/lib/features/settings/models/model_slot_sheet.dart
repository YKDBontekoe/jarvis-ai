import 'dart:async';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';

import '../../../json_maps.dart';
import '../../../theme.dart';
import '../../../ui/feature_kit.dart';
import '../../../ui/jarvis_ui.dart';
import '../../../ui/phosphor_icons.dart';
import 'model_catalog.dart';
import 'model_picker_sheet.dart';
import 'speech_preview_player.dart';

/// Edits one purpose: its provider, model, reasoning effort or voice, and fallbacks. Returns the saved settings.
Future<ModelSettingsData?> showModelSlotSheet(
  BuildContext context, {
  required ModelSettingsApi api,
  required ModelSettingsData data,
  required ModelSlot slot,
}) => showModalBottomSheet<ModelSettingsData>(
  context: context,
  isScrollControlled: true,
  useSafeArea: true,
  showDragHandle: true,
  builder: (context) => ModelSlotSheet(api: api, data: data, slot: slot),
);

class ModelSlotSheet extends StatefulWidget {
  const ModelSlotSheet({
    required this.api,
    required this.data,
    required this.slot,
    super.key,
  });

  final ModelSettingsApi api;
  final ModelSettingsData data;
  final ModelSlot slot;

  @override
  State<ModelSlotSheet> createState() => _ModelSlotSheetState();
}

class _ModelSlotSheetState extends State<ModelSlotSheet> {
  late String _provider;
  String? _model;
  String? _modelName;
  List<String> _efforts = const [];
  String? _effort;
  String? _voice;
  List<CatalogVoice> _voices = const [];
  late List<ModelAssignment> _fallbacks;
  bool _saving = false;
  bool _previewing = false;
  String? _error;

  ModelSlot get _slot => widget.slot;

  List<ProviderStatus> get _providers => [
    for (final provider in widget.data.providers)
      if (provider.serves(_slot)) provider,
  ];

  bool get _optional => _slot != ModelSlot.primary;

  @override
  void initState() {
    super.initState();
    final current = widget.data.assignments[_slot];
    _fallbacks = [...?widget.data.fallbacks[_slot]];
    final usable = _providers.where((p) => p.usable).toList();
    _provider =
        current?.provider ??
        (usable.any((p) => p.preferred)
            ? usable.firstWhere((p) => p.preferred).id
            : usable.isNotEmpty
            ? usable.first.id
            : _providers.first.id);
    _model = current?.model;
    _modelName = current?.model;
    _effort = current?.reasoningEffort;
    _voice = current?.voice;
    if (_model != null) unawaited(_loadDetails(_model!));
  }

  /// Reasoning levels and voices of the current model, from the catalog.
  Future<void> _loadDetails(String model) async {
    try {
      final page = await widget.api.catalog(
        _slot,
        provider: _provider,
        search: model,
      );
      final match = page.models.where((m) => m.id == model).firstOrNull;
      if (!mounted) return;
      setState(() {
        _modelName = match?.name ?? model;
        _efforts = match?.efforts ?? const [];
        if (_effort != null && !_efforts.contains(_effort)) _effort = null;
      });
    } on DioException {
      // The row keeps the id; efforts stay hidden until the catalog answers.
    }
    if (_slot.hasVoice) await _loadVoices(model);
  }

  Future<void> _loadVoices(String model) async {
    try {
      final voices = await widget.api.voices(_provider, model);
      if (!mounted) return;
      setState(() {
        _voices = voices;
        if (_voice == null && voices.isNotEmpty) _voice = voices.first.id;
      });
    } on DioException {
      if (mounted) setState(() => _voices = const []);
    }
  }

  ProviderStatus? get _providerStatus => widget.data.provider(_provider);

  Future<void> _pick() async {
    final status = _providerStatus;
    if (status == null) return;
    final picked = await showModelPicker(
      context,
      api: widget.api,
      slot: _slot,
      provider: _provider,
      providerName: status.name,
      selected: _model,
    );
    if (picked == null || !mounted) return;
    setState(() {
      _model = picked.id;
      _modelName = picked.name;
      _efforts = picked.efforts;
      if (_effort != null && !_efforts.contains(_effort)) _effort = null;
      _voices = const [];
      _voice = null;
      _error = null;
    });
    if (_slot.hasVoice) await _loadVoices(picked.id);
  }

  Future<void> _addFallback() async {
    final candidates = _providers.where((p) => p.usable).toList();
    if (candidates.isEmpty) return;
    final provider = candidates.length == 1
        ? candidates.first
        : await showModalBottomSheet<ProviderStatus>(
            context: context,
            showDragHandle: true,
            builder: (context) => SafeArea(
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  for (final candidate in candidates)
                    ListTile(
                      title: Text(candidate.name),
                      onTap: () => Navigator.pop(context, candidate),
                    ),
                ],
              ),
            ),
          );
    if (provider == null || !mounted) return;
    if (provider.id == 'codex' && _slot != ModelSlot.realtime) {
      setState(() => _fallbacks.add(const ModelAssignment(provider: 'codex')));
      return;
    }
    final picked = await showModelPicker(
      context,
      api: widget.api,
      slot: _slot,
      provider: provider.id,
      providerName: provider.name,
    );
    if (picked == null || !mounted) return;
    setState(
      () => _fallbacks.add(
        ModelAssignment(provider: provider.id, model: picked.id),
      ),
    );
  }

  ModelAssignment? get _assignment {
    if (_provider == 'codex') {
      return ModelAssignment(
        provider: 'codex',
        model: _slot == ModelSlot.realtime ? null : _model,
        reasoningEffort: _effort,
      );
    }
    final model = _model;
    if (model == null) return null;
    return ModelAssignment(
      provider: _provider,
      model: model,
      reasoningEffort: _slot.isLanguage ? _effort : null,
      voice: _slot.hasVoice ? _voice : null,
    );
  }

  Future<void> _save({bool clear = false}) async {
    final assignment = clear ? null : _assignment;
    if (!clear && assignment == null) {
      setState(() => _error = 'Choose a model first.');
      return;
    }
    setState(() {
      _saving = true;
      _error = null;
    });
    try {
      final data = await widget.api.saveSlot(
        _slot,
        assignment,
        fallbacks: clear ? const [] : _fallbacks,
      );
      if (mounted) Navigator.pop(context, data);
    } on DioException catch (error) {
      if (!mounted) return;
      setState(() {
        _saving = false;
        _error =
            firstProblemMessage(error.response?.data) ??
            'Could not save the ${_slot.title.toLowerCase()} model.';
      });
    }
  }

  Future<void> _preview() async {
    final assignment = _assignment;
    if (assignment == null) return;
    setState(() {
      _previewing = true;
      _error = null;
    });
    try {
      final audio = await widget.api.preview(assignment);
      await speechPreviewPlayer.play(audio);
    } on DioException catch (error) {
      if (mounted) {
        setState(
          () => _error =
              firstProblemMessage(error.response?.data) ??
              'Could not play a sample of this voice.',
        );
      }
    } catch (_) {
      if (mounted) setState(() => _error = 'Could not play the sample.');
    } finally {
      if (mounted) setState(() => _previewing = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final colors = JarvisColors.of(context);
    final status = _providerStatus;
    final needsKey = status != null && !status.usable;
    final codex = _provider == 'codex';
    return Padding(
      padding: EdgeInsets.only(bottom: MediaQuery.viewInsetsOf(context).bottom),
      child: SingleChildScrollView(
        padding: const EdgeInsets.fromLTRB(20, 0, 20, 24),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Text(_slot.title, style: Theme.of(context).textTheme.titleLarge),
            const SizedBox(height: 4),
            Text(_slot.description, style: TextStyle(color: colors.inkSoft)),
            const SizedBox(height: 16),
            if (_providers.length > 1)
              SegmentedPills<String>(
                keyPrefix: 'slot-provider',
                options: [
                  for (final provider in _providers)
                    (provider.id, _shortName(provider.id, provider.name)),
                ],
                selected: _provider,
                onSelected: _saving
                    ? null
                    : (value) => setState(() {
                        _provider = value;
                        _model = null;
                        _modelName = null;
                        _efforts = const [];
                        _effort = null;
                        _voices = const [];
                        _voice = null;
                        _error = null;
                      }),
              ),
            const SizedBox(height: 12),
            if (needsKey)
              InlineNotice(
                message: 'Add a ${status.name} API key in Models first.',
                tone: NoticeTone.info,
              )
            else if (codex && _slot == ModelSlot.realtime)
              const InlineNotice(
                message: 'Codex realtime uses the voice model configured on the host’s Codex CLI.',
                tone: NoticeTone.info,
              )
            else
              SurfaceCard(
                key: const Key('slot-model'),
                onTap: _saving ? null : (codex ? null : _pick),
                padding: const EdgeInsets.fromLTRB(14, 12, 12, 12),
                child: Row(
                  children: [
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text('MODEL', style: JarvisType.capsOf(context)),
                          const SizedBox(height: 2),
                          Text(
                            _modelName ??
                                (codex ? 'Account default' : 'Choose a model'),
                            style: const TextStyle(fontWeight: FontWeight.w600),
                          ),
                          if (_model != null && _modelName != _model)
                            Text(
                              _model!,
                              style: TextStyle(
                                color: colors.inkSoft,
                                fontSize: 13,
                              ),
                            ),
                        ],
                      ),
                    ),
                    if (!codex)
                      Icon(
                        PhosphorIconsRegular.caretRight,
                        color: colors.muted,
                      ),
                    if (codex)
                      TextButton(
                        onPressed: _pickCodex,
                        child: const Text('Change'),
                      ),
                  ],
                ),
              ),
            if (_efforts.isNotEmpty && _slot.isLanguage) ...[
              const SizedBox(height: 12),
              DropdownButtonFormField<String>(
                key: const Key('slot-effort'),
                isExpanded: true,
                initialValue: _effort ?? '',
                decoration: const InputDecoration(
                  labelText: 'Reasoning effort',
                ),
                items: [
                  const DropdownMenuItem(
                    value: '',
                    child: Text('Model default'),
                  ),
                  for (final effort in _efforts)
                    DropdownMenuItem(value: effort, child: Text(effort)),
                ],
                onChanged: (value) =>
                    setState(() => _effort = value == '' ? null : value),
              ),
            ],
            if (_slot.hasVoice && !codex && _model != null) ...[
              const SizedBox(height: 12),
              if (_voices.isNotEmpty)
                DropdownButtonFormField<String>(
                  key: const Key('slot-voice'),
                  isExpanded: true,
                  initialValue: _voices.any((v) => v.id == _voice)
                      ? _voice
                      : null,
                  decoration: const InputDecoration(labelText: 'Voice'),
                  items: [
                    for (final voice in _voices)
                      DropdownMenuItem(
                        value: voice.id,
                        child: Text(
                          voice.description == null
                              ? voice.name
                              : '${voice.name} · ${voice.description}',
                          overflow: TextOverflow.ellipsis,
                        ),
                      ),
                  ],
                  onChanged: (value) => setState(() => _voice = value),
                )
              else
                TextFormField(
                  key: const Key('slot-voice-id'),
                  initialValue: _voice,
                  autocorrect: false,
                  decoration: const InputDecoration(
                    labelText: 'Voice id',
                    helperText: 'This provider does not list its voices; paste a voice id.',
                  ),
                  onChanged: (value) =>
                      _voice = value.trim().isEmpty ? null : value.trim(),
                ),
              if (_slot == ModelSlot.textToSpeech) ...[
                const SizedBox(height: 8),
                Align(
                  alignment: Alignment.centerLeft,
                  child: PillAction(
                    key: const Key('slot-preview'),
                    label: _previewing ? 'Playing…' : 'Preview voice',
                    icon: PhosphorIconsRegular.play,
                    compact: true,
                    onPressed: _previewing ? null : _preview,
                  ),
                ),
              ],
            ],
            if (!codex || _slot != ModelSlot.realtime) ...[
              const GroupLabel('If it fails'),
              if (_fallbacks.isEmpty)
                Text(
                  'No fallback. Jarvis tries another provider only if you add one.',
                  style: TextStyle(color: colors.inkSoft),
                ),
              for (final (index, fallback) in _fallbacks.indexed)
                ListTile(
                  contentPadding: EdgeInsets.zero,
                  leading: Text(
                    '${index + 1}',
                    style: TextStyle(color: colors.muted),
                  ),
                  title: Text(fallback.model ?? 'Codex account default'),
                  subtitle: Text(
                    widget.data.provider(fallback.provider)?.name ??
                        fallback.provider,
                  ),
                  trailing: IconButton(
                    tooltip: 'Remove fallback',
                    icon: const Icon(PhosphorIconsRegular.x),
                    onPressed: () => setState(() => _fallbacks.removeAt(index)),
                  ),
                ),
              if (_fallbacks.length < 3)
                Align(
                  alignment: Alignment.centerLeft,
                  child: TextButton.icon(
                    key: const Key('slot-add-fallback'),
                    onPressed: _saving ? null : _addFallback,
                    icon: const Icon(PhosphorIconsRegular.plus, size: 18),
                    label: const Text('Add fallback'),
                  ),
                ),
            ],
            if (_error != null)
              InlineNotice(
                message: _error!,
                tone: NoticeTone.danger,
                margin: const EdgeInsets.only(top: 12),
              ),
            const SizedBox(height: 16),
            Wrap(
              spacing: 8,
              runSpacing: 8,
              alignment: WrapAlignment.end,
              children: [
                if (_optional && widget.data.assignments[_slot] != null)
                  PillAction(
                    key: const Key('slot-clear'),
                    label: switch (_slot) {
                      ModelSlot.embedding => 'Use server default',
                      ModelSlot.fast || ModelSlot.voice => 'Use chat model',
                      _ => 'Turn off',
                    },
                    onPressed: _saving ? null : () => _save(clear: true),
                  ),
                PillAction(
                  key: const Key('slot-save'),
                  label: _saving ? 'Saving…' : 'Save',
                  primary: true,
                  onPressed: _saving || needsKey ? null : _save,
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }

  /// Codex models come from the installed CLI and are few, so they are a simple list.
  Future<void> _pickCodex() async {
    final picked = await showModelPicker(
      context,
      api: widget.api,
      slot: _slot,
      provider: 'codex',
      providerName: 'Codex',
      selected: _model,
    );
    if (picked == null || !mounted) return;
    setState(() {
      _model = picked.id;
      _modelName = picked.name;
      _efforts = picked.efforts;
      if (_effort != null && !_efforts.contains(_effort)) _effort = null;
    });
  }

  static String _shortName(String id, String name) => switch (id) {
    'vercel' => 'AI Gateway',
    'codex' => 'Codex',
    _ => name,
  };
}
