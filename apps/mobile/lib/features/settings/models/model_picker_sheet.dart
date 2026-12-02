import 'dart:async';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';

import '../../../json_maps.dart';
import '../../../theme.dart';
import '../../../ui/jarvis_ui.dart';
import '../../../ui/phosphor_icons.dart';
import 'model_catalog.dart';

/// Opens the purpose-filtered model list for [slot] from [provider] and returns the picked model.
Future<CatalogModel?> showModelPicker(
  BuildContext context, {
  required ModelSettingsApi api,
  required ModelSlot slot,
  required String provider,
  required String providerName,
  String? selected,
}) => showModalBottomSheet<CatalogModel>(
  context: context,
  isScrollControlled: true,
  useSafeArea: true,
  showDragHandle: true,
  builder: (context) => FractionallySizedBox(
    heightFactor: .9,
    child: ModelPicker(
      api: api,
      slot: slot,
      provider: provider,
      providerName: providerName,
      selected: selected,
    ),
  ),
);

/// Lists only models that can serve [slot]: search, capability chips, sort, unit prices and the current choice.
class ModelPicker extends StatefulWidget {
  const ModelPicker({
    required this.api,
    required this.slot,
    required this.provider,
    required this.providerName,
    this.selected,
    super.key,
  });

  final ModelSettingsApi api;
  final ModelSlot slot;
  final String provider;
  final String providerName;
  final String? selected;

  @override
  State<ModelPicker> createState() => _ModelPickerState();
}

class _ModelPickerState extends State<ModelPicker> {
  final _search = TextEditingController();
  final Set<String> _capabilities = {};
  String _sort = 'name';
  CatalogPage? _page;
  String? _error;
  bool _loading = true;
  Timer? _debounce;
  CancelToken? _cancel;

  List<(String, String)> get _chips => [
    if (widget.slot.isLanguage) ...[
      ('vision', 'Vision'),
      ('reasoning', 'Reasoning'),
    ],
    if (widget.slot == ModelSlot.speechToText ||
        widget.slot == ModelSlot.textToSpeech)
      ('streaming', 'Streaming'),
    ('free', 'Free'),
  ];

  @override
  void initState() {
    super.initState();
    unawaited(_load());
  }

  @override
  void dispose() {
    _debounce?.cancel();
    _cancel?.cancel();
    _search.dispose();
    super.dispose();
  }

  Future<void> _load() async {
    _cancel?.cancel();
    final cancel = _cancel = CancelToken();
    setState(() => _loading = true);
    try {
      final page = await widget.api.catalog(
        widget.slot,
        provider: widget.provider,
        search: _search.text,
        capabilities: _capabilities,
        sort: _sort,
        cancel: cancel,
      );
      if (!mounted || cancel != _cancel) return;
      setState(() {
        _page = page;
        _error = page.models.isEmpty && page.errors.isNotEmpty
            ? page.errors.first
            : null;
        _loading = false;
      });
    } on DioException catch (error) {
      if (!mounted || CancelToken.isCancel(error) || cancel != _cancel) return;
      setState(() {
        _loading = false;
        _error =
            firstProblemMessage(error.response?.data) ??
            'Could not load ${widget.providerName}’s models.';
      });
    }
  }

  void _onSearch(String _) {
    _debounce?.cancel();
    _debounce = Timer(const Duration(milliseconds: 250), _load);
  }

  @override
  Widget build(BuildContext context) {
    final colors = JarvisColors.of(context);
    final page = _page;
    final models = page?.models ?? const <CatalogModel>[];
    return Padding(
      padding: const EdgeInsets.fromLTRB(16, 0, 16, 0),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Text(
            'Choose a ${widget.slot.noun}',
            style: Theme.of(context).textTheme.titleLarge,
          ),
          const SizedBox(height: 4),
          Text(
            'From ${widget.providerName}. Only ${widget.slot.noun}s that fit '
            '${widget.slot.title.toLowerCase()} are listed.',
            style: TextStyle(color: colors.inkSoft),
          ),
          const SizedBox(height: 12),
          TextField(
            key: const Key('model-search'),
            controller: _search,
            autofocus: false,
            textInputAction: TextInputAction.search,
            onChanged: _onSearch,
            decoration: InputDecoration(
              hintText: 'Search ${widget.slot.noun}s',
              prefixIcon: const Icon(PhosphorIconsRegular.magnifyingGlass),
              suffixIcon: SearchClearButton(
                controller: _search,
                onCleared: () => unawaited(_load()),
              ),
            ),
          ),
          const SizedBox(height: 8),
          Wrap(
            spacing: 8,
            runSpacing: 6,
            crossAxisAlignment: WrapCrossAlignment.center,
            children: [
              for (final (id, label) in _chips)
                FilterChip(
                  key: Key('capability-$id'),
                  label: Text(label),
                  selected: _capabilities.contains(id),
                  onSelected: (on) {
                    setState(
                      () =>
                          on ? _capabilities.add(id) : _capabilities.remove(id),
                    );
                    unawaited(_load());
                  },
                ),
              PopupMenuButton<String>(
                key: const Key('model-sort'),
                tooltip: 'Sort models',
                initialValue: _sort,
                onSelected: (value) {
                  setState(() => _sort = value);
                  unawaited(_load());
                },
                itemBuilder: (_) => const [
                  PopupMenuItem(value: 'name', child: Text('Name')),
                  PopupMenuItem(value: 'price', child: Text('Lowest price')),
                  PopupMenuItem(value: 'newest', child: Text('Newest')),
                  PopupMenuItem(
                    value: 'context',
                    child: Text('Longest context'),
                  ),
                ],
                child: Chip(
                  avatar: const Icon(PhosphorIconsRegular.sliders, size: 16),
                  label: Text(switch (_sort) {
                    'price' => 'Lowest price',
                    'newest' => 'Newest',
                    'context' => 'Longest context',
                    _ => 'Name',
                  }),
                ),
              ),
            ],
          ),
          if (page != null && !_loading && _error == null)
            Padding(
              padding: const EdgeInsets.fromLTRB(4, 8, 4, 4),
              child: Text(
                page.total == models.length
                    ? _count(page.total)
                    : 'Showing ${models.length} of ${_count(page.total)}',
                style: TextStyle(color: colors.muted, fontSize: 13),
              ),
            ),
          Expanded(
            child: _loading && page == null
                ? const LoadingState()
                : _error != null
                ? ErrorState(message: _error!, onRetry: _load)
                : models.isEmpty
                ? EmptyState(
                    icon: PhosphorIconsRegular.magnifyingGlass,
                    title: 'No ${widget.slot.noun}s match',
                    message: _search.text.isEmpty && _capabilities.isEmpty
                        ? '${widget.providerName} has no ${widget.slot.noun}s for this account.'
                        : 'Try another search or fewer filters.',
                  )
                : ListView.builder(
                    keyboardDismissBehavior:
                        ScrollViewKeyboardDismissBehavior.onDrag,
                    padding: const EdgeInsets.only(bottom: 24),
                    itemCount: models.length,
                    itemBuilder: (context, index) => _ModelTile(
                      model: models[index],
                      slot: widget.slot,
                      selected: models[index].id == widget.selected,
                      onTap: models[index].available
                          ? () => Navigator.pop(context, models[index])
                          : null,
                    ),
                  ),
          ),
        ],
      ),
    );
  }

  String _count(int count) =>
      count == 1 ? '1 ${widget.slot.noun}' : '$count ${widget.slot.noun}s';
}

class _ModelTile extends StatelessWidget {
  const _ModelTile({
    required this.model,
    required this.slot,
    required this.selected,
    required this.onTap,
  });

  final CatalogModel model;
  final ModelSlot slot;
  final bool selected;
  final VoidCallback? onTap;

  @override
  Widget build(BuildContext context) {
    final colors = JarvisColors.of(context);
    final price = model.priceLabel();
    final tags = [
      if (model.tools && slot.isLanguage) 'Tools',
      if (model.vision) 'Vision',
      if (model.reasoning) 'Reasoning',
      if (model.streaming && !slot.isLanguage) 'Streaming',
      if (model.contextLength case final context? when context > 0)
        '${_tokens(context)} context',
    ];
    return Semantics(
      button: onTap != null,
      selected: selected,
      label: model.name,
      child: Opacity(
        opacity: model.available ? 1 : .55,
        child: Material(
          color: selected ? colors.accentSoft : Colors.transparent,
          borderRadius: BorderRadius.circular(16),
          child: InkWell(
            key: Key('model-${model.id}'),
            borderRadius: BorderRadius.circular(16),
            onTap: onTap,
            child: Padding(
              padding: const EdgeInsets.fromLTRB(12, 10, 12, 10),
              child: Row(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          model.name,
                          style: const TextStyle(fontWeight: FontWeight.w600),
                        ),
                        Text(
                          model.id,
                          style: TextStyle(color: colors.inkSoft, fontSize: 13),
                          overflow: TextOverflow.ellipsis,
                        ),
                        if (!model.available && model.unavailable != null)
                          Text(
                            model.unavailable!,
                            style: TextStyle(
                              color: colors.warning,
                              fontSize: 13,
                            ),
                          ),
                        if (tags.isNotEmpty || price.isNotEmpty)
                          Padding(
                            padding: const EdgeInsets.only(top: 4),
                            child: Wrap(
                              spacing: 6,
                              runSpacing: 4,
                              children: [
                                for (final tag in tags) _Tag(tag),
                                if (price.isNotEmpty)
                                  Text(
                                    price,
                                    style: TextStyle(
                                      color: colors.inkSoft,
                                      fontSize: 12.5,
                                      fontFeatures: const [
                                        FontFeature.tabularFigures(),
                                      ],
                                    ),
                                  ),
                              ],
                            ),
                          ),
                      ],
                    ),
                  ),
                  if (selected)
                    Padding(
                      padding: const EdgeInsets.only(left: 8),
                      child: Icon(
                        PhosphorIconsRegular.check,
                        color: colors.accent,
                        semanticLabel: 'Selected',
                      ),
                    ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
  }

  static String _tokens(int count) => count >= 1000000
      ? '${(count / 1000000).toStringAsFixed(count % 1000000 == 0 ? 0 : 1)}M'
      : '${(count / 1000).round()}K';
}

class _Tag extends StatelessWidget {
  const _Tag(this.label);

  final String label;

  @override
  Widget build(BuildContext context) {
    final colors = JarvisColors.of(context);
    return DecoratedBox(
      decoration: BoxDecoration(
        color: colors.surfaceMuted,
        borderRadius: BorderRadius.circular(JarvisRadii.sm),
      ),
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 1),
        child: Text(
          label,
          style: TextStyle(fontSize: 11.5, color: colors.inkSoft),
        ),
      ),
    );
  }
}
