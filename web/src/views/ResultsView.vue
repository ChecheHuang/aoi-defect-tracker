<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, watch } from 'vue'
import {
  ApiError, DEFECT_TYPES, getMachines, queryResults, reviewResult,
  type AoiVerdict, type DefectType, type InspectionResult, type Machine, type Paged, type ReviewStatus,
} from '../api'
import DateRange from '../components/DateRange.vue'
import { addDays, DEFECT_LABELS, formatTaipei, REVIEW_LABELS, taipeiToday } from '../format'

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
const reviewForm = reactive({ reviewedBy: '', note: '' })
const reviewError = ref('')

const totalPages = computed(() => (data.value ? Math.max(1, Math.ceil(data.value.total / PAGE_SIZE)) : 1))

async function load() {
  error.value = ''
  try {
    data.value = await queryResults({
      from: filters.from,
      to: filters.to,
      machine: filters.machine || undefined,
      verdict: filters.verdict || undefined,
      defectType: filters.defectType || undefined,
      reviewStatus: filters.reviewStatus || undefined,
      page: page.value,
      pageSize: PAGE_SIZE,
    })
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : '查詢失敗'
  }
}

// 篩選條件改變時回到第一頁
watch(filters, () => {
  page.value = 1
  load()
})
watch(page, load)

const openReview = (row: InspectionResult) => {
  reviewing.value = row
  reviewError.value = ''
  reviewForm.note = ''
}

// 用 showModal() 開啟：有背景遮罩、焦點鎖在對話框內、Esc 可關閉
watch(reviewing, async (row) => {
  await nextTick()
  if (row && !dialog.value?.open) dialog.value?.showModal()
  if (!row && dialog.value?.open) dialog.value.close()
})

async function submitReview(status: 'ConfirmedDefect' | 'FalseCall') {
  if (!reviewing.value) return
  reviewError.value = ''
  try {
    await reviewResult({ id: reviewing.value.id, status, reviewedBy: reviewForm.reviewedBy, note: reviewForm.note || undefined })
    reviewing.value = null
    await load()
  } catch (e) {
    reviewError.value = e instanceof ApiError ? e.message : '複判失敗'
  }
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
            <td><span class="tag" :class="r.aoiVerdict === 'Ok' ? 'ok' : 'ng'">{{ r.aoiVerdict.toUpperCase() }}</span></td>
            <td>{{ r.defectType ? DEFECT_LABELS[r.defectType] : '—' }}</td>
            <td><span class="tag" :class="r.reviewStatus">{{ REVIEW_LABELS[r.reviewStatus] }}</span></td>
            <td>{{ r.reviewedBy ?? '—' }}</td>
            <td><button v-if="r.reviewStatus === 'Pending'" type="button" @click="openReview(r)">複判</button></td>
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
        <h3>複判 {{ reviewing.panelSerial }}</h3>
        <p class="muted">
          {{ reviewing.machineCode }}・{{ formatTaipei(reviewing.inspectedAtUtc) }}・AOI 判定：{{ reviewing.defectType ? DEFECT_LABELS[reviewing.defectType] : '' }}
        </p>
        <label>複判人員 <input v-model="reviewForm.reviewedBy" required maxlength="50" autofocus /></label>
        <label>備註 <textarea v-model="reviewForm.note" maxlength="500" rows="2" /></label>
        <p v-if="reviewError" class="error" role="alert">{{ reviewError }}</p>
        <div class="actions">
          <button type="button" class="danger" :disabled="!reviewForm.reviewedBy.trim()" @click="submitReview('ConfirmedDefect')">真不良</button>
          <button type="button" class="primary" :disabled="!reviewForm.reviewedBy.trim()" @click="submitReview('FalseCall')">誤判</button>
          <button type="button" @click="reviewing = null">取消</button>
        </div>
      </form>
    </dialog>
  </section>
</template>
