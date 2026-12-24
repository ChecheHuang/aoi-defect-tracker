<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import VChart from 'vue-echarts'
import { use } from 'echarts/core'
import { BarChart, LineChart } from 'echarts/charts'
import { GridComponent, LegendComponent, TooltipComponent } from 'echarts/components'
import { CanvasRenderer } from 'echarts/renderers'
import {
  ApiError, downloadExcel, getAiAgreement, getAiEvaluation, getAlerts, getDefects, getYield,
  type AiAgreementSummary, type AiEvaluationReport, type AlertList, type DefectCount, type YieldSummary,
} from '../api'
import DateRange from '../components/DateRange.vue'
import {
  addDays, ALERT_DELIVERY_LABELS, ALERT_RULE_LABELS, DEFECT_LABELS, formatPercent, formatSampleRate, formatTaipei, taipeiToday,
} from '../format'

use([LineChart, BarChart, GridComponent, LegendComponent, TooltipComponent, CanvasRenderer])

const today = taipeiToday()
const range = reactive({ from: addDays({ date: today, days: -6 }), to: today })
const byDay = ref<YieldSummary[]>([])
const byMachine = ref<YieldSummary[]>([])
const defects = ref<DefectCount[]>([])
const agreement = ref<AiAgreementSummary | null>(null)
const evaluation = ref<AiEvaluationReport | null>(null)
// 最近的告警跟日期區間無關，載入一次就好
const alerts = ref<AlertList | null>(null)
const error = ref('')

// 只採用最後一次送出的查詢結果（先送的可能比較晚回來）
let latestQuery = 0

async function load() {
  if (!range.from || !range.to) return
  const ticket = ++latestQuery
  error.value = ''
  try {
    const loaded = await Promise.all([
      getYield({ ...range, groupBy: 'Day' }),
      getYield({ ...range, groupBy: 'Machine' }),
      getDefects(range),
      getAiAgreement(range),
      getAiEvaluation(range),
    ])
    if (ticket === latestQuery) [byDay.value, byMachine.value, defects.value, agreement.value, evaluation.value] = loaded
  } catch (e) {
    if (ticket !== latestQuery) return
    ;[byDay.value, byMachine.value, defects.value, agreement.value, evaluation.value] = [[], [], [], null, null]
    error.value = e instanceof ApiError ? e.message : '載入失敗'
  }
}

const percentAxis = { type: 'value', min: (v: { min: number }) => Math.floor(v.min * 100) / 100, max: 1, axisLabel: { formatter: (v: number) => formatPercent(v) } }

const yieldChart = computed(() => ({
  tooltip: { trigger: 'axis', valueFormatter: (v: number) => formatPercent(v) },
  // ECharts 6 的圖例預設在下面，會壓到日期
  legend: { data: ['AOI 良率', '實際良率'], top: 0 },
  grid: { left: 64, right: 24, top: 40, bottom: 32 },
  xAxis: { type: 'category', data: byDay.value.map((d) => d.group) },
  yAxis: percentAxis,
  series: [
    { name: 'AOI 良率', type: 'line', data: byDay.value.map((d) => d.aoiYield) },
    { name: '實際良率', type: 'line', data: byDay.value.map((d) => d.actualYield) },
  ],
}))

const defectChart = computed(() => ({
  tooltip: { trigger: 'axis' },
  grid: { left: 64, right: 24, top: 24, bottom: 32 },
  xAxis: { type: 'category', data: defects.value.map((d) => DEFECT_LABELS[d.defectType]) },
  yAxis: { type: 'value', name: '片數' },
  series: [{ type: 'bar', data: defects.value.map((d) => d.count) }],
}))

// 畫片數而不是百分比：樣本少時百分比會誤導，片數不會
const thresholdChart = computed(() => {
  const rows = evaluation.value?.thresholds ?? []
  return {
    tooltip: { trigger: 'axis' },
    legend: { data: ['達到門檻', '其中與人一致'], top: 0 },
    grid: { left: 64, right: 24, top: 40, bottom: 32 },
    xAxis: { type: 'category', data: rows.map((t) => `信心 ≥ ${t.minConfidence}`) },
    yAxis: { type: 'value', name: '片數', minInterval: 1 },
    series: [
      { name: '達到門檻', type: 'bar', data: rows.map((t) => t.coverage.count) },
      { name: '其中與人一致', type: 'bar', data: rows.map((t) => t.agreement.count) },
    ],
  }
})

const defectTypeLabel = (type: AiEvaluationReport['byDefectType'][number]['aoiDefectType']) => (type ? DEFECT_LABELS[type] : '未分類')

async function exportExcel() {
  error.value = ''
  try {
    await downloadExcel(range)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : '匯出失敗'
  }
}

async function loadAlerts() {
  try {
    alerts.value = await getAlerts()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : '載入告警失敗'
  }
}

watch(range, load)
onMounted(() => Promise.all([load(), loadAlerts()]))
</script>

<template>
  <section>
    <h2>良率報表</h2>
    <form class="filters" @submit.prevent>
      <DateRange v-model:from="range.from" v-model:to="range.to" />
      <button type="button" class="primary" @click="exportExcel">匯出 Excel</button>
    </form>

    <p v-if="error" class="error" role="alert">{{ error }}</p>

    <div class="grid">
      <div class="card">
        <h3>每日良率（台灣日期）</h3>
        <VChart class="chart" :option="yieldChart" autoresize />
      </div>
      <div class="card">
        <h3>缺陷分佈</h3>
        <VChart class="chart" :option="defectChart" autoresize />
      </div>
    </div>

    <div v-if="agreement" class="card">
      <h3>AI 初判與人工複判</h3>
      <ul class="stats">
        <li><span>一致率</span><b>{{ formatSampleRate({ count: agreement.agreed, outOf: agreement.compared, rate: agreement.agreementRate }) }}</b></li>
        <li><span>比較片數</span><b>{{ agreement.compared }}</b></li>
        <li><span>AI 說真不良、人判誤判</span><b>{{ agreement.aiDefectHumanFalseCall }}</b></li>
        <li><span>AI 說誤判、人判真不良</span><b class="ng">{{ agreement.aiFalseCallHumanDefect }}</b></li>
      </ul>
      <p class="muted">只算這段期間已複判、且有 AI 建議的面板；同一片有多張影像時用最後一個建議。不到 30 片時只顯示片數。</p>
    </div>

    <div v-if="evaluation" class="card">
      <h3>AI 初判評估</h3>
      <p class="muted">
        共 {{ evaluation.panels }} 片已複判且有 AI 建議的面板（同一片取最後上傳、有建議的那張影像）。
        分母少於 {{ evaluation.minSampleForRate }} 片時只顯示片數，不算百分比。
      </p>
      <template v-if="evaluation.panels">
        <table>
          <caption>依 AOI 判的缺陷類型：AI 建議 × 人工判定</caption>
          <thead>
            <tr>
              <th>AOI 缺陷類型</th><th>片數</th>
              <th>AI 真不良・人真不良</th><th>AI 真不良・人誤判</th><th>AI 誤判・人真不良</th><th>AI 誤判・人誤判</th>
              <th>一致</th><th>缺陷類型與 AOI 相同</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="d in evaluation.byDefectType" :key="d.aoiDefectType ?? 'none'">
              <td>{{ defectTypeLabel(d.aoiDefectType) }}</td><td>{{ d.matrix.total }}</td>
              <td>{{ d.matrix.aiDefectHumanDefect }}</td><td>{{ d.matrix.aiDefectHumanFalseCall }}</td>
              <td class="ng">{{ d.matrix.aiFalseCallHumanDefect }}</td><td>{{ d.matrix.aiFalseCallHumanFalseCall }}</td>
              <td>{{ formatSampleRate(d.agreement) }}</td><td>{{ formatSampleRate(d.defectTypeMatch) }}</td>
            </tr>
            <tr>
              <th>合計</th><td>{{ evaluation.overall.total }}</td>
              <td>{{ evaluation.overall.aiDefectHumanDefect }}</td><td>{{ evaluation.overall.aiDefectHumanFalseCall }}</td>
              <td class="ng">{{ evaluation.overall.aiFalseCallHumanDefect }}</td><td>{{ evaluation.overall.aiFalseCallHumanFalseCall }}</td>
              <td>{{ formatSampleRate(evaluation.agreement) }}</td><td></td>
            </tr>
          </tbody>
        </table>
        <p class="muted">「AI 誤判・人真不良」是最危險的一格：照 AI 的建議放行，就會漏掉真的不良。缺陷類型只在 AI 與人都判真不良時比。</p>

        <div class="grid">
          <table>
            <caption>信心門檻：只採用信心夠高的建議</caption>
            <thead><tr><th>門檻</th><th>涵蓋（達到門檻）</th><th>一致率（達到門檻的面板中）</th></tr></thead>
            <tbody>
              <tr v-for="t in evaluation.thresholds" :key="t.minConfidence">
                <td>信心 ≥ {{ t.minConfidence }}</td><td>{{ formatSampleRate(t.coverage) }}</td><td>{{ formatSampleRate(t.agreement) }}</td>
              </tr>
            </tbody>
          </table>
          <VChart class="chart" :option="thresholdChart" autoresize />
        </div>
        <p class="muted">門檻越高，達到門檻的面板越少（涵蓋率下降），但留下來的建議通常越準；模型自己報的信心沒有校準過，要看這張表決定門檻。</p>
      </template>
    </div>

    <div v-if="alerts" class="card">
      <h3>最近的良率告警</h3>
      <p v-if="!alerts.enabled" class="muted">沒有設定 webhook（ALERT_WEBHOOK_URL），告警目前停用：不會評估新的事件，下面是停用前留下的紀錄。</p>
      <table v-if="alerts.items.length">
        <thead><tr><th>時間</th><th>機台</th><th>日期</th><th>規則</th><th>內容</th><th>送出</th></tr></thead>
        <tbody>
          <tr v-for="a in alerts.items" :key="a.id">
            <td>{{ formatTaipei(a.createdAtUtc) }}</td><td>{{ a.machineCode }}</td><td>{{ a.taiwanDate }}</td>
            <td>{{ ALERT_RULE_LABELS[a.rule] }}</td><td>{{ a.message }}</td>
            <td :class="{ ng: a.deliveryStatus === 'Failed' }">
              {{ ALERT_DELIVERY_LABELS[a.deliveryStatus] }}（{{ a.attempts }} 次）<template v-if="a.lastError"><br /><small>{{ a.lastError }}</small></template>
            </td>
          </tr>
        </tbody>
      </table>
      <p v-else-if="alerts.enabled" class="muted">還沒有告警。</p>
    </div>

    <h3>各機台</h3>
    <table>
      <thead>
        <tr><th>機台</th><th>總片數</th><th>AOI NG</th><th>待複判</th><th>真不良</th><th>誤判</th><th>AOI 良率</th><th>實際良率</th><th>誤判率</th></tr>
      </thead>
      <tbody>
        <tr v-for="m in byMachine" :key="m.group">
          <td>{{ m.group }}</td><td>{{ m.total }}</td><td>{{ m.aoiNg }}</td><td>{{ m.pending }}</td>
          <td>{{ m.confirmedDefect }}</td><td>{{ m.falseCall }}</td>
          <td>{{ formatPercent(m.aoiYield) }}</td><td><b>{{ formatPercent(m.actualYield) }}</b></td><td>{{ formatPercent(m.falseCallRate) }}</td>
        </tr>
        <tr v-if="!byMachine.length"><td colspan="9" class="muted">這段期間沒有資料</td></tr>
      </tbody>
    </table>
  </section>
</template>
