// Build against the pinned upstream TESTNET daemon libraries, NOT libzanonote.
// Only public test keys are used. Coinbase keys and proofs are randomized.
// Output: height, fork, tx version, blob, mining hash, block ID, ID after nonce change.
#include "currency_core/currency_format_utils.h"
#include "currency_core/basic_pow_helpers.h"
#include "currency_core/core_runtime_config.h"
#include <iostream>
#include <string>

int main()
{
    using namespace currency;
    using namespace epee::string_tools;
    account_public_address miner{};
    if(!get_account_address_from_str(miner, "ZxCUF69qnXfJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QZTJpRac5J8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzm1szXwYhs1"))
        return 1;
    const auto config = get_default_core_runtime_config();
    for(unsigned height : {31u, 851u, 852u, 1051u, 500001u, 1052u, 500002u})
    {
        block b{};
        b.major_version = height < 851 ? 2 : 3;
        b.timestamp = 1780000000 + height;
        b.prev_id = crypto::cn_fast_hash("parent", 6);
        size_t fork = 0;
        const auto version = get_tx_version_and_hardfork_id(height, config.hard_forks, fork);
        if(fork >= 6)
            b.miner_tx.extra.push_back(etc_coinbase_block_cumulative_size{0});
        uint64_t reward = 0, total = 0;
        if(!construct_miner_tx(height, 100000, 0, 0, 0, miner, miner, b.miner_tx,
            reward, total, version, fork, "mc-0123456789abcdef0123456789abcdef"))
            return 2;
        // Three and four tree leaves including coinbase. Synthetic hash
        // lists exercise the block serializer, not transaction validation.
        if(height == 1052 || height == 500002)
        {
            for(auto& extra : b.miner_tx.extra)
                if(auto size = boost::get<etc_coinbase_block_cumulative_size>(&extra))
                    size->v = 32769;
            for(unsigned i = 0; i < (height == 1052 ? 2u : 3u); ++i)
            {
                const auto label = std::string("tx") + std::to_string(i);
                b.tx_hashes.push_back(crypto::cn_fast_hash(label.data(), label.size()));
            }
        }
        const auto bytes = block_to_blob(b);
        block parsed{};
        if(!parse_and_validate_block_from_blob(bytes, parsed) || block_to_blob(parsed) != bytes ||
            get_block_height(parsed) != height)
            return 3;
        const auto id = get_block_hash(parsed);
        const auto mining = get_block_header_mining_hash(parsed);
        parsed.nonce = 0x0102030405060708ULL;
        std::cout << "ZVECTOR " << height << " " << fork << " " << version << " "
            << buff_to_hex_nodelimer(bytes) << " " << epee::string_tools::pod_to_hex(mining) << " "
            << epee::string_tools::pod_to_hex(id) << " " << epee::string_tools::pod_to_hex(get_block_hash(parsed)) << std::endl;
    }
}
