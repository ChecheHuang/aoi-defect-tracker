<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, watch } from 'vue'
import {
  ApiError, DEFECT_TYPES, getMachines, getReviews, queryResults, reviewResult,
  type AiSuggestion, type AoiVerdict, type DefectType, type InspectionResult, type Machine, type Paged, type ReviewEvent, type ReviewStatus,
} from '../api'
import DateRange from '../components/DateRange.vue'
import DefectImages from '../components/DefectImages.vue'
import { addDays, AI_VERDICT_LABELS, DEFECT_LABELS, formatPercent, formatTaipei, REVIEW_LABELS, taipeiToday } from '../format'
import { canImportAndReview } from '../session'

const PAGE_SIZE = 50

const today = taipeiToday()
const filters = reactive({
  from: addDays({ date: today, days: -6 }),
  to: today,
  machine: '',
  verdict: 'Ng' as AoiVerdict | '',
  defectType: '' as DefectType | '',
  reviewStatus: 'Pending' as ReviewStatus | '',
})
const page = ref(1)
const data = ref<Paged<InspectionResult> | null>(null)
const machines = ref<Machine[]>([])
const error = ref('')

const reviewing = ref<InspectionResult | null>(null)
const dialog = ref<HTMLDialogElement | null>(null)
const reviewForm = reactive({ note: '' })
const reviewError = ref('')
const history = ref<ReviewEvent[]>([])
// 影像元件回報的最新 AI 建議，放在複判按鈕旁邊對照；只是參考，按哪個由人決定
const aiSuggestion = ref<AiSuggestion | null>(null)

type Verdict = 'ConfirmedDefect' | 'FalseCall'
const VERDICTS: Verdict[] = ['ConfirmedDefect', 'FalseCall']

const isRejudging = computed(() => reviewing.value !== null && reviewing.value.reviewStatus !== 'Pending')
// 已經是這個結果的按鈕不顯示；改判一定要寫理由
const availableVerdicts = computed(() => VERDICTS.filter((v) => v !== reviewing.value?.reviewStatus))
const canSubmit = computed(() => !isRejudging.value || reviewForm.note.trim() !== '')

const rowAction = (row: InspectionResult): string | null => {
  if (row.reviewStatus === 'NotRequired') return null
  // 檢視者也要能看瑕疵影像與 AI 建議，所以待複判的也能打開
  if (!canImportAndReview.value) return '檢視'
  return row.reviewStatus === 'Pending' ? '複判' : '改判'
}

const totalPages = computed(() => (data.value ? Math.max(1, Math.ceil(data.value.total / PAGE_SIZE)) : 1))

// 快速切換篩選時，先送出的查詢可能比較晚回來；只採用最後一次送出的結果，畫面才不會跟篩選條件對不上
let latestQuery = 0

async function load() {
  // 日期欄位被清空時不查
  if (!filters.from || !filters.to) return
  const ticket = ++latestQuery
  error.value = ''
  try {
    const result = await queryResults({
      from: filters.from,
      to: filters.to,
      machine: filters.machine || undefined,
      verdict: filters.verdict || undefined,
      defectType: filters.defectType || undefined,
      reviewStatus: filters.reviewStatus || undefined,
      page: page.value,
      pageSize: PAGE_SIZE,
    })
    if (ticket === latestQuery) data.value = result
  } catch (e) {
    if (ticket !== latestQuery) return
    // 查詢失敗就清掉舊資料，不要讓舊數字配上新的篩選條件
    data.value = null
    error.value = e instanceof ApiError ? e.message : '查詢失敗'
  }
}

watch(filters, () => {
  page.value = 1
  load()
})
watch(page, load)

async function openReview(row: InspectionResult) {
  reviewing.value = row
  reviewError.value = ''
  reviewForm.note = ''
  history.value = []
  aiSuggestion.value = null
  try {
    history.value = await getReviews(row.id)
  } catch (e) {
    reviewError.value = e instanceof ApiError ? e.message : '讀取複判歷史失敗'
  }
}

// 要用 showModal() 才會有遮罩，Esc 也才能關
watch(reviewing, async (row) => {
  await nextTick()
  if (row && !dialog.value?.open) dialog.value?.showModal()
  if (!row && dialog.value?.open) dialog.value.close()
})

async function submitReview(status: Verdict) {
  if (!reviewing.value) return
  reviewError.value = ''
  try {
    await reviewResult({ id: reviewing.value.id, status, seenStatus: reviewing.value.reviewStatus, note: reviewForm.note || undefined })
    reviewing.value = null
  } catch (e) {
    reviewError.value = e instanceof ApiError ? e.message : '複判失敗'
  }
  // 失敗也要重抓：被別人搶先判過時，清單上那一列已經過期了
  await load()
}

onMounted(async () => {
  machines.value = await getMachines()
  await load()
})
</script>

<template>
  <section>
    <h2>檢測結果與複判</h2>
    <form class="filters" @submit.prevent>
      <DateRange v-model:from="filters.from" v-model:to="filters.to" />
      <label>機台
        <select v-model="filters.machine">
          <option value="">全部</option>
          <option v-for="m in machines" :key="m.id" :value="m.code">{{ m.code }}（{{ m.line }}）</option>
        </select>
      </label>
      <label>判定
        <select v-model="filters.verdict"><option value="">全部</option><option value="Ok">OK</option><option value="Ng">NG</option></select>
      </label>
      <label>缺陷
        <select v-model="filters.defectType">
          <option value="">全部</option>
          <option v-for="d in DEFECT_TYPES" :key="d" :value="d">{{ DEFECT_LABELS[d] }}</option>
        </select>
      </label>
      <label>複判
        <select v-model="filters.reviewStatus">
          <option value="">全部</option>
          <option v-for="(label, key) in REVIEW_LABELS" :key="key" :value="key">{{ label }}</option>
        </select>
      </label>
    </form>

    <p v-if="error" class="error" role="alert">{{ error }}</p>

    <template v-if="data">
      <p class="muted">共 {{ data.total }} 筆</p>
      <table>
        <thead>
          <tr><th>檢測時間</th><th>機台</th><th>面板序號</th><th>判定</th><th>缺陷</th><th>複判</th><th>複判人員</th><th></th></tr>
        </thead>
        <tbody>
          <tr v-for="r in data.items" :key="r.id">
            <td>{{ formatTaipei(r.inspectedAtUtc) }}</td>
            <td>{{ r.machineCode }}</td>
            <td class="mono">{{ r.panelSerial }}</td>
            <td>{{ r.aoiVerdict.toUpperCase() }}</td>
            <td>{{ r.defectType ? DEFECT_LABELS[r.defectType] : '—' }}</td>
            <td><span class="tag" :class="r.reviewStatus">{{ REVIEW_LABELS[r.reviewStatus] }}</span></td>
            <td>{{ r.reviewedByName ?? r.reviewedBy ?? '—' }}</td>
            <td><button v-if="rowAction(r)" type="button" @click="openReview(r)">{{ rowAction(r) }}</button></td>
          </tr>
          <tr v-if="!data.items.length"><td colspan="8" class="muted">沒有符合條件的資料</td></tr>
        </tbody>
      </table>
      <nav class="pager">
        <button type="button" :disabled="page <= 1" @click="page--">上一頁</button>
        <span>{{ page }} / {{ totalPages }}</span>
        <button type="button" :disabled="page >= totalPages" @click="page++">下一頁</button>
      </nav>
    </template>

    <dialog ref="dialog" class="dialog" @close="reviewing = null">
      <form v-if="reviewing" method="dialog" @submit.prevent>
        <h3>{{ rowAction(reviewing) }} {{ reviewing.panelSerial }}</h3>
        <p class="muted">
          {{ reviewing.machineCode }}・{{ formatTaipei(reviewing.inspectedAtUtc) }}・AOI 判定：{{ reviewing.defectType ? DEFECT_LABELS[reviewing.defectType] : '' }}
        </p>
        <table v-if="history.length" class="history">
          <caption>複判歷史</caption>
          <thead><tr><th>時間</th><th>人員</th><th>變更</th><th>備註</th></tr></thead>
          <tbody>
            <tr v-for="h in history" :key="h.reviewedAtUtc + h.toStatus">
              <td>{{ formatTaipei(h.reviewedAtUtc) }}</td>
              <td>{{ h.reviewedByName ?? h.reviewedBy }}</td>
              <td>{{ REVIEW_LABELS[h.fromStatus] }} → {{ REVIEW_LABELS[h.toStatus] }}</td>
              <td>{{ h.note ?? '—' }}</td>
            </tr>
          </tbody>
        </table>
        <DefectImages :key="reviewing.id" :result-id="reviewing.id" :can-upload="canImportAndReview" @suggestion="aiSuggestion = $event" />
        <p v-if="aiSuggestion" class="ai-hint">
          AI 建議：<b>{{ AI_VERDICT_LABELS[aiSuggestion.verdict!] }}</b>
          <template v-if="aiSuggestion.defectType">（疑似{{ DEFECT_LABELS[aiSuggestion.defectType] }}）</template>
          ・信心 {{ formatPercent(aiSuggestion.confidence) }}。僅供參考，結果由複判人員決定。
        </p>
        <label v-if="canImportAndReview">
          {{ isRejudging ? '改判理由（必填）' : '備註' }}
          <textarea v-model="reviewForm.note" maxlength="500" rows="2" :required="isRejudging" autofocus />
        </label>
        <p v-if="reviewError" class="error" role="alert">{{ reviewError }}</p>
        <div class="actions">
          <template v-if="canImportAndReview">
            <button
              v-for="v in availableVerdicts" :key="v" type="button"
              :class="v === 'ConfirmedDefect' ? 'danger' : 'primary'" :disabled="!canSubmit" @click="submitReview(v)"
            >
              {{ isRejudging ? '改判為' : '' }}{{ REVIEW_LABELS[v] }}
            </button>
          </template>
          <button type="button" @click="reviewing = null">{{ canImportAndReview ? '取消' : '關閉' }}</button>
        </div>
      </form>
    </dialog>
  </section>
</template>
