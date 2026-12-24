<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { ApiError, getBatches, importCsv, type Batch, type ImportResult } from '../api'
import { BATCH_SOURCE_LABELS, formatTaipei } from '../format'

const result = ref<ImportResult | null>(null)
const batches = ref<Batch[]>([])
const error = ref('')
const isUploading = ref(false)
const isDragging = ref(false)

const loadBatches = async () => {
  batches.value = await getBatches()
}

async function upload(file: File | undefined) {
  if (!file || isUploading.value) return
  error.value = ''
  result.value = null
  isUploading.value = true
  try {
    result.value = await importCsv(file)
    await loadBatches()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : '上傳失敗，請稍後再試'
  } finally {
    isUploading.value = false
  }
}

const onDrop = (event: DragEvent) => {
  isDragging.value = false
  upload(event.dataTransfer?.files[0])
}

const onPick = (event: Event) => {
  const input = event.target as HTMLInputElement
  upload(input.files?.[0])
  input.value = ''
}

onMounted(loadBatches)
</script>

<template>
  <section>
    <h2>匯入 AOI 檢測結果</h2>
    <label
      class="dropzone"
      :class="{ dragging: isDragging }"
      @dragover.prevent="isDragging = true"
      @dragleave="isDragging = false"
      @drop.prevent="onDrop"
    >
      <input type="file" accept=".csv" hidden :disabled="isUploading" @change="onPick" />
      <strong>{{ isUploading ? '匯入中…' : '拖放 CSV 到這裡，或點擊選擇檔案' }}</strong>
      <small>欄位：machine_code, panel_serial, inspected_at, verdict, defect_type（時間為台灣時間）</small>
      <small>機台也可以把檔案丟進共用資料夾，由系統自動匯入（匯入紀錄的來源會標「自動匯入」）</small>
    </label>

    <p v-if="error" class="error" role="alert">{{ error }}</p>

    <div v-if="result" class="card">
      <h3>{{ result.fileName }}</h3>
      <ul class="stats">
        <li><span>總列數</span><b>{{ result.totalRows }}</b></li>
        <li><span>成功匯入</span><b class="ok">{{ result.accepted }}</b></li>
        <li><span>重複略過</span><b>{{ result.duplicates }}</b></li>
        <li><span>錯誤</span><b :class="{ ng: result.errors.length }">{{ result.errors.length }}</b></li>
      </ul>
      <table v-if="result.errors.length">
        <thead><tr><th>行號</th><th>原因</th></tr></thead>
        <tbody>
          <tr v-for="e in result.errors" :key="e.lineNumber"><td>{{ e.lineNumber }}</td><td>{{ e.reason }}</td></tr>
        </tbody>
      </table>
    </div>

    <h3>匯入紀錄</h3>
    <table>
      <thead><tr><th>#</th><th>檔名</th><th>來源</th><th>匯入時間</th><th>總列數</th><th>成功</th></tr></thead>
      <tbody>
        <tr v-for="b in batches" :key="b.id">
          <td>{{ b.id }}</td><td>{{ b.fileName }}</td><td>{{ BATCH_SOURCE_LABELS[b.source] }}</td><td>{{ formatTaipei(b.importedAtUtc) }}</td>
          <td>{{ b.totalRows }}</td><td>{{ b.acceptedRows }}</td>
        </tr>
        <tr v-if="!batches.length"><td colspan="6" class="muted">尚無匯入紀錄</td></tr>
      </tbody>
    </table>
  </section>
</template>
