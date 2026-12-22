#include <errno.h>
#include <ctype.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

#include <zephyr/bluetooth/bluetooth.h>
#include <zephyr/bluetooth/conn.h>
#include <zephyr/bluetooth/gatt.h>
#include <zephyr/device.h>
#include <zephyr/drivers/uart.h>
#include <zephyr/kernel.h>
#include <zephyr/sys/atomic.h>

#define UART_NODE DT_NODELABEL(uart0)
#define UART_BAUDRATE_TEXT "460800"

#define CMD_MAX_LEN 96
/* ATT payload for MTU=247: 247 - 3 (opcode + handle) = 244 */
#define BLE_TX_CHUNK_MAX 244
#define BLE_ADV_FLAG 0
#define BLE_CONN_FLAG 1
#define BRIDGE_FLAG 2
#define CMD_TOO_LONG_FLAG 3
#define CMD_QUEUE_FULL_FLAG 4
#define BLE_TX_QUEUE_FULL_FLAG 5
#define NUS_NOTIFY_ENABLED_FLAG 6
#define BRIDGE_RX_QUEUE_FULL_FLAG 7
#define BRIDGE_FLUSH_DELAY_MS 2

static const struct device *const uart_dev = DEVICE_DT_GET(UART_NODE);

enum command_source {
	COMMAND_SOURCE_UART,
	COMMAND_SOURCE_BLE,
};

struct command_msg {
	uint8_t source;
	char text[CMD_MAX_LEN];
};

static atomic_t app_flags;
static struct bt_conn *current_conn;

struct ble_tx_msg {
	uint16_t len;
	uint8_t control;
	uint8_t data[BLE_TX_CHUNK_MAX];
};

struct bridge_rx_msg {
	uint16_t len;
	uint8_t data[BLE_TX_CHUNK_MAX];
};

K_MUTEX_DEFINE(uart_tx_mutex);
K_MUTEX_DEFINE(conn_mutex);
K_MSGQ_DEFINE(cmd_msgq, sizeof(struct command_msg), 6, 4);
K_MSGQ_DEFINE(ble_tx_msgq, sizeof(struct ble_tx_msg), 64, 4);
K_MSGQ_DEFINE(bridge_rx_msgq, sizeof(struct bridge_rx_msg), 56, 4);

static void command_work_handler(struct k_work *work);
static K_WORK_DEFINE(command_work, command_work_handler);
static void ble_tx_work_handler(struct k_work *work);
static K_WORK_DEFINE(ble_tx_work, ble_tx_work_handler);
static void bridge_rx_work_handler(struct k_work *work);
static K_WORK_DEFINE(bridge_rx_work, bridge_rx_work_handler);
static void bridge_flush_work_handler(struct k_work *work);
static K_WORK_DELAYABLE_DEFINE(bridge_flush_work, bridge_flush_work_handler);

static char uart_line[CMD_MAX_LEN];
static size_t uart_line_len;
static char ble_line[CMD_MAX_LEN];
static size_t ble_line_len;
static struct k_spinlock bridge_tx_lock;
static uint8_t bridge_tx_buf[BLE_TX_CHUNK_MAX];
static size_t bridge_tx_len;

static struct bt_uuid_128 nus_uuid = BT_UUID_INIT_128(
	BT_UUID_128_ENCODE(0x6e400001, 0xb5a3, 0xf393, 0xe0a9, 0xe50e24dcca9e));
static struct bt_uuid_128 nus_rx_uuid = BT_UUID_INIT_128(
	BT_UUID_128_ENCODE(0x6e400002, 0xb5a3, 0xf393, 0xe0a9, 0xe50e24dcca9e));
static struct bt_uuid_128 nus_tx_uuid = BT_UUID_INIT_128(
	BT_UUID_128_ENCODE(0x6e400003, 0xb5a3, 0xf393, 0xe0a9, 0xe50e24dcca9e));

static const struct bt_data adv_data[] = {
	BT_DATA_BYTES(BT_DATA_FLAGS, BT_LE_AD_GENERAL | BT_LE_AD_NO_BREDR),
	BT_DATA_BYTES(BT_DATA_UUID128_ALL,
		      BT_UUID_128_ENCODE(0x6e400001, 0xb5a3, 0xf393,
					 0xe0a9, 0xe50e24dcca9e)),
};

static const struct bt_data scan_rsp[] = {
	BT_DATA(BT_DATA_NAME_COMPLETE, CONFIG_BT_DEVICE_NAME,
		sizeof(CONFIG_BT_DEVICE_NAME) - 1),
};

static void uart_write(const uint8_t *data, size_t len)
{
	k_mutex_lock(&uart_tx_mutex, K_FOREVER);

	for (size_t i = 0; i < len; i++) {
		uart_poll_out(uart_dev, data[i]);
	}

	k_mutex_unlock(&uart_tx_mutex);
}

static void uart_puts(const char *text)
{
	uart_write((const uint8_t *)text, strlen(text));
}

static bool copy_current_conn(struct bt_conn **conn)
{
	bool copied = false;

	k_mutex_lock(&conn_mutex, K_FOREVER);
	if (current_conn != NULL) {
		*conn = bt_conn_ref(current_conn);
		copied = true;
	}
	k_mutex_unlock(&conn_mutex);

	return copied;
}

static void ble_tx_enqueue_ex(const uint8_t *data, size_t len, bool control)
{
	while (len > 0) {
		struct ble_tx_msg msg = { 0 };
		size_t chunk_len = MIN(len, sizeof(msg.data));

		msg.len = chunk_len;
		msg.control = control ? 1U : 0U;
		memcpy(msg.data, data, chunk_len);

		if (k_msgq_put(&ble_tx_msgq, &msg, K_NO_WAIT) != 0) {
			atomic_set_bit(&app_flags, BLE_TX_QUEUE_FULL_FLAG);
			break;
		}

		data += chunk_len;
		len -= chunk_len;
	}

	k_work_submit(&ble_tx_work);
}

static void ble_tx_enqueue(const uint8_t *data, size_t len)
{
	ble_tx_enqueue_ex(data, len, false);
}

static void ble_puts(const char *text)
{
	ble_tx_enqueue_ex((const uint8_t *)text, strlen(text), true);
}

static void command_reply(enum command_source source, const char *text)
{
	if (source == COMMAND_SOURCE_BLE) {
		ble_puts(text);
	} else {
		uart_puts(text);
	}
}

static void queue_command(enum command_source source, const char *text, size_t len)
{
	struct command_msg msg = {
		.source = (uint8_t)source,
	};
	size_t copy_len = MIN(len, sizeof(msg.text) - 1U);

	memcpy(msg.text, text, copy_len);
	msg.text[copy_len] = '\0';

	if (k_msgq_put(&cmd_msgq, &msg, K_NO_WAIT) == 0) {
		k_work_submit(&command_work);
	} else {
		atomic_set_bit(&app_flags, CMD_QUEUE_FULL_FLAG);
		k_work_submit(&command_work);
	}
}

static void uart_status(void)
{
	uart_puts("STATUS BLE=");
	uart_puts(atomic_test_bit(&app_flags, BLE_CONN_FLAG) ? "CONNECTED" : "DISCONNECTED");
	uart_puts(" MODE=");
	uart_puts(atomic_test_bit(&app_flags, BRIDGE_FLAG) ? "BRIDGE" : "COMMAND");
	uart_puts(" ADV=");
	uart_puts(atomic_test_bit(&app_flags, BLE_ADV_FLAG) ? "1" : "0");
	uart_puts(" NOTIFY=");
	uart_puts(atomic_test_bit(&app_flags, NUS_NOTIFY_ENABLED_FLAG) ? "1" : "0");
	uart_puts(" BAUD=" UART_BAUDRATE_TEXT "\r\n");
}

static int adv_start(void)
{
	int err = bt_le_adv_start(BT_LE_ADV_CONN_FAST_2, adv_data, ARRAY_SIZE(adv_data),
				  scan_rsp, ARRAY_SIZE(scan_rsp));

	if (err == 0) {
		atomic_set_bit(&app_flags, BLE_ADV_FLAG);
	} else if (err == -EALREADY) {
		err = 0;
		atomic_set_bit(&app_flags, BLE_ADV_FLAG);
	} else {
		atomic_clear_bit(&app_flags, BLE_ADV_FLAG);
	}

	return err;
}

static void nus_ccc_changed(const struct bt_gatt_attr *attr, uint16_t value)
{
	ARG_UNUSED(attr);

	if ((value & BT_GATT_CCC_NOTIFY) != 0) {
		atomic_set_bit(&app_flags, NUS_NOTIFY_ENABLED_FLAG);
	} else {
		atomic_clear_bit(&app_flags, NUS_NOTIFY_ENABLED_FLAG);
	}
}

static void ble_command_rx_byte(uint8_t byte)
{
	if (byte == '\r' || byte == '\n') {
		if (ble_line_len > 0) {
			queue_command(COMMAND_SOURCE_BLE, ble_line, ble_line_len);
			ble_line_len = 0;
		}
		return;
	}

	if (ble_line_len < (sizeof(ble_line) - 1U)) {
		ble_line[ble_line_len++] = (char)byte;
	} else {
		ble_line_len = 0;
		ble_puts("ERROR CMD_TOO_LONG\r\n");
	}
}

static ssize_t nus_rx_write(struct bt_conn *conn, const struct bt_gatt_attr *attr,
			    const void *buf, uint16_t len, uint16_t offset,
			    uint8_t flags)
{
	ARG_UNUSED(conn);
	ARG_UNUSED(attr);
	ARG_UNUSED(flags);

	if (offset != 0) {
		return BT_GATT_ERR(BT_ATT_ERR_INVALID_OFFSET);
	}

	if (atomic_test_bit(&app_flags, BRIDGE_FLAG)) {
		const uint8_t *data = buf;

		while (len > 0U) {
			struct bridge_rx_msg msg = { 0 };
			uint16_t chunk_len = MIN(len, sizeof(msg.data));

			msg.len = chunk_len;
			memcpy(msg.data, data, chunk_len);

			if (k_msgq_put(&bridge_rx_msgq, &msg, K_NO_WAIT) != 0) {
				atomic_set_bit(&app_flags, BRIDGE_RX_QUEUE_FULL_FLAG);
				break;
			}

			data += chunk_len;
			len -= chunk_len;
		}

		k_work_submit(&bridge_rx_work);
	} else {
		const uint8_t *data = buf;

		for (uint16_t i = 0; i < len; i++) {
			ble_command_rx_byte(data[i]);
		}
	}

	return len;
}

BT_GATT_SERVICE_DEFINE(nus_service,
	BT_GATT_PRIMARY_SERVICE(&nus_uuid),
	BT_GATT_CHARACTERISTIC(&nus_tx_uuid.uuid, BT_GATT_CHRC_NOTIFY,
			       BT_GATT_PERM_NONE, NULL, NULL, NULL),
	BT_GATT_CCC(nus_ccc_changed, BT_GATT_PERM_READ | BT_GATT_PERM_WRITE),
	BT_GATT_CHARACTERISTIC(&nus_rx_uuid.uuid,
			       BT_GATT_CHRC_WRITE | BT_GATT_CHRC_WRITE_WITHOUT_RESP,
			       BT_GATT_PERM_WRITE, NULL, nus_rx_write, NULL),
);

static void connected(struct bt_conn *conn, uint8_t err)
{
	struct bt_le_conn_param fast_param = {
		.interval_min = 6,
		.interval_max = 6,
		.latency = 0,
		.timeout = 400,
	};
#if defined(CONFIG_BT_USER_PHY_UPDATE)
	struct bt_conn_le_phy_param phy_param = {
		.options = BT_CONN_LE_PHY_OPT_NONE,
		.pref_rx_phy = BT_GAP_LE_PHY_2M,
		.pref_tx_phy = BT_GAP_LE_PHY_2M,
	};
#endif

	if (err != 0) {
		(void)adv_start();
		return;
	}

	k_mutex_lock(&conn_mutex, K_FOREVER);
	current_conn = bt_conn_ref(conn);
	k_mutex_unlock(&conn_mutex);

	atomic_clear_bit(&app_flags, BLE_ADV_FLAG);
	atomic_set_bit(&app_flags, BLE_CONN_FLAG);
	atomic_clear_bit(&app_flags, BRIDGE_FLAG);
	(void)bt_conn_le_param_update(conn, &fast_param);
#if defined(CONFIG_BT_USER_PHY_UPDATE)
	(void)bt_conn_le_phy_update(conn, &phy_param);
#endif
	uart_puts("BLE CONNECTED\r\n");
}

static void disconnected(struct bt_conn *conn, uint8_t reason)
{
	ARG_UNUSED(conn);
	ARG_UNUSED(reason);

	k_mutex_lock(&conn_mutex, K_FOREVER);
	if (current_conn != NULL) {
		bt_conn_unref(current_conn);
		current_conn = NULL;
	}
	k_mutex_unlock(&conn_mutex);

	atomic_clear_bit(&app_flags, BLE_CONN_FLAG);
	atomic_clear_bit(&app_flags, BRIDGE_FLAG);
	k_msgq_purge(&bridge_rx_msgq);
	uart_puts("BLE DISCONNECTED\r\n");
	(void)adv_start();
}

BT_CONN_CB_DEFINE(conn_callbacks) = {
	.connected = connected,
	.disconnected = disconnected,
};

static void ble_tx_work_handler(struct k_work *work)
{
	struct ble_tx_msg msg;
	struct bt_conn *conn = NULL;

	ARG_UNUSED(work);

	if (atomic_test_and_clear_bit(&app_flags, BLE_TX_QUEUE_FULL_FLAG)) {
		uart_puts("ERROR BLE_TX_QUEUE_FULL\r\n");
	}

	if (!atomic_test_bit(&app_flags, NUS_NOTIFY_ENABLED_FLAG) ||
	    !copy_current_conn(&conn)) {
		k_msgq_purge(&ble_tx_msgq);
		return;
	}

	while (k_msgq_get(&ble_tx_msgq, &msg, K_NO_WAIT) == 0) {
		int err = 0;

		if ((msg.control == 0U) && !atomic_test_bit(&app_flags, BRIDGE_FLAG)) {
			continue;
		}

		for (uint8_t retry = 0U; retry < 20U; retry++) {
			err = bt_gatt_notify(conn, &nus_service.attrs[2], msg.data, msg.len);
			if (err == 0) {
				break;
			}

			k_sleep(K_MSEC(5));
		}

		if (err != 0) {
			if (k_msgq_put_front(&ble_tx_msgq, &msg) != 0) {
				atomic_set_bit(&app_flags, BLE_TX_QUEUE_FULL_FLAG);
			}
			k_work_submit(&ble_tx_work);
			break;
		}
	}

	bt_conn_unref(conn);
}

static void bridge_rx_work_handler(struct k_work *work)
{
	struct bridge_rx_msg msg;

	ARG_UNUSED(work);

	while (k_msgq_get(&bridge_rx_msgq, &msg, K_NO_WAIT) == 0) {
		if (!atomic_test_bit(&app_flags, BRIDGE_FLAG)) {
			continue;
		}

		uart_write(msg.data, msg.len);
	}
}

static void bridge_flush_buffer(void)
{
	uint8_t data[BLE_TX_CHUNK_MAX];
	size_t len;
	k_spinlock_key_t key;

	key = k_spin_lock(&bridge_tx_lock);
	len = bridge_tx_len;
	if (len > 0U) {
		memcpy(data, bridge_tx_buf, len);
		bridge_tx_len = 0U;
	}
	k_spin_unlock(&bridge_tx_lock, key);

	if (len > 0U) {
		ble_tx_enqueue(data, len);
	}
}

static void bridge_flush_work_handler(struct k_work *work)
{
	ARG_UNUSED(work);
	bridge_flush_buffer();
}

static void normalize_command(char *cmd)
{
	char *src = cmd;
	char *dst = cmd;
	bool last_was_space = true;

	while (*src != '\0' && isspace((unsigned char)*src)) {
		src++;
	}

	for (; *src != '\0'; src++) {
		unsigned char c = (unsigned char)*src;

		if (isspace(c)) {
			if (!last_was_space) {
				*dst++ = ' ';
				last_was_space = true;
			}
			continue;
		}

		*dst++ = (char)toupper(c);
		last_was_space = false;
	}

	if (dst > cmd && dst[-1] == ' ') {
		dst--;
	}

	*dst = '\0';
}

static bool command_matches(const char *cmd, const char *a, const char *b, const char *c)
{
	return strcmp(cmd, a) == 0 || strcmp(cmd, b) == 0 || strcmp(cmd, c) == 0;
}

static void bridge_rx_byte(uint8_t byte)
{
	uint8_t data[BLE_TX_CHUNK_MAX];
	size_t len = 0U;
	k_spinlock_key_t key;

	key = k_spin_lock(&bridge_tx_lock);
	bridge_tx_buf[bridge_tx_len++] = byte;
	if (bridge_tx_len == sizeof(bridge_tx_buf)) {
		len = bridge_tx_len;
		memcpy(data, bridge_tx_buf, len);
		bridge_tx_len = 0U;
	}
	k_spin_unlock(&bridge_tx_lock, key);

	if (len > 0U) {
		ble_tx_enqueue(data, len);
	} else {
		(void)k_work_reschedule(&bridge_flush_work, K_MSEC(BRIDGE_FLUSH_DELAY_MS));
	}
}

static void command_work_handler(struct k_work *work)
{
	struct command_msg msg;

	ARG_UNUSED(work);

	if (atomic_test_and_clear_bit(&app_flags, CMD_TOO_LONG_FLAG)) {
		uart_puts("ERROR CMD_TOO_LONG\r\n");
	}

	if (atomic_test_and_clear_bit(&app_flags, CMD_QUEUE_FULL_FLAG)) {
		uart_puts("ERROR CMD_QUEUE_FULL\r\n");
	}

	while (k_msgq_get(&cmd_msgq, &msg, K_NO_WAIT) == 0) {
		char *cmd = msg.text;
		enum command_source source = (enum command_source)msg.source;

		normalize_command(cmd);

		if (cmd[0] == '\0') {
			continue;
		}

		if (strcmp(cmd, "STATUS") == 0) {
			if (source == COMMAND_SOURCE_BLE) {
				ble_puts("STATUS BLE=");
				ble_puts(atomic_test_bit(&app_flags, BLE_CONN_FLAG) ? "CONNECTED" : "DISCONNECTED");
				ble_puts(" MODE=");
				ble_puts(atomic_test_bit(&app_flags, BRIDGE_FLAG) ? "BRIDGE" : "COMMAND");
				ble_puts(" ADV=");
				ble_puts(atomic_test_bit(&app_flags, BLE_ADV_FLAG) ? "1" : "0");
				ble_puts(" NOTIFY=");
				ble_puts(atomic_test_bit(&app_flags, NUS_NOTIFY_ENABLED_FLAG) ? "1" : "0");
				ble_puts(" BAUD=" UART_BAUDRATE_TEXT "\r\n");
			} else {
				uart_status();
			}
		} else if (command_matches(cmd, "MODE ON", "BRIDGE ON", "ENTER")) {
			if (!atomic_test_bit(&app_flags, BLE_CONN_FLAG)) {
				command_reply(source, "ERROR NOT_CONNECTED\r\n");
			} else {
				atomic_set_bit(&app_flags, BRIDGE_FLAG);
				command_reply(source, "OK MODE=BRIDGE\r\n");
			}
		} else if (command_matches(cmd, "MODE OFF", "BRIDGE OFF", "EXIT")) {
			atomic_clear_bit(&app_flags, BRIDGE_FLAG);
			k_msgq_purge(&bridge_rx_msgq);
			command_reply(source, "OK MODE=COMMAND\r\n");
		} else if (command_matches(cmd, "DISCONNECT", "DISC", "BLE DISCONNECT")) {
			struct bt_conn *conn = NULL;

			atomic_clear_bit(&app_flags, BRIDGE_FLAG);
			k_msgq_purge(&bridge_rx_msgq);
			(void)copy_current_conn(&conn);

			if (conn == NULL) {
				command_reply(source, "OK ADVERTISING\r\n");
				(void)adv_start();
			} else {
				command_reply(source, "OK DISCONNECTING\r\n");
				(void)bt_conn_disconnect(conn, BT_HCI_ERR_REMOTE_USER_TERM_CONN);
				bt_conn_unref(conn);
			}
		} else if (strcmp(cmd, "HELP") == 0) {
			command_reply(source, "CMDS STATUS, MODE ON, MODE OFF, DISCONNECT\r\n");
		} else {
			command_reply(source, "ERROR UNKNOWN_CMD\r\n");
		}
	}
}

static void uart_rx_byte(uint8_t byte)
{
	char cmd[CMD_MAX_LEN];

	if (atomic_test_bit(&app_flags, BRIDGE_FLAG)) {
		bridge_rx_byte(byte);
		return;
	}

	if (byte == '\r' || byte == '\n') {
		if (uart_line_len == 0) {
			return;
		}

		uart_line[uart_line_len] = '\0';
		memcpy(cmd, uart_line, uart_line_len + 1);
		size_t cmd_len = uart_line_len;
		uart_line_len = 0;

		queue_command(COMMAND_SOURCE_UART, cmd, cmd_len);
		return;
	}

	if (uart_line_len < (sizeof(uart_line) - 1)) {
		uart_line[uart_line_len++] = (char)byte;
	} else {
		uart_line_len = 0;
		atomic_set_bit(&app_flags, CMD_TOO_LONG_FLAG);
		k_work_submit(&command_work);
	}
}

static void uart_isr(const struct device *dev, void *user_data)
{
	uint8_t buf[16];

	ARG_UNUSED(user_data);

	while (uart_irq_update(dev) && uart_irq_is_pending(dev)) {
		if (!uart_irq_rx_ready(dev)) {
			continue;
		}

		int len = uart_fifo_read(dev, buf, sizeof(buf));

		for (int i = 0; i < len; i++) {
			uart_rx_byte(buf[i]);
		}
	}
}

int main(void)
{
	int err;

	if (!device_is_ready(uart_dev)) {
		return 0;
	}

	uart_irq_callback_user_data_set(uart_dev, uart_isr, NULL);
	uart_irq_rx_enable(uart_dev);

	uart_puts("READY NAME=MS50SFA1 BAUD=" UART_BAUDRATE_TEXT "\r\n");

	err = bt_enable(NULL);
	if (err != 0) {
		uart_puts("ERROR BT_ENABLE\r\n");
		return 0;
	}

	err = adv_start();
	if (err != 0) {
		uart_puts("ERROR ADV_START\r\n");
		return 0;
	}

	uart_puts("BLE ADVERTISING\r\n");

	return 0;
}
